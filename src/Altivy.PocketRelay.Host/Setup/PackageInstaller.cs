using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Altivy.PocketRelay.Host.Setup;

[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed record ReleaseInfo(string Tag, IReadOnlyDictionary<string, Uri> Assets)
{
    public string Version => ProductVersion.Strip(Tag);
}

/// <summary>Releases publicadas do Pocket Relay.</summary>
internal interface IReleaseSource
{
    /// <summary>Release da tag (<c>v0.3.0</c>), ou a última estável sem tag.</summary>
    Task<ReleaseInfo> GetAsync(string? tag, CancellationToken cancellationToken);

    Task DownloadAsync(Uri url, string destination, CancellationToken cancellationToken);
}

/// <summary>Releases do GitHub (repositório público, sem token). O proxy vem de <c>HTTPS_PROXY</c>.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class GitHubReleaseSource : IReleaseSource, IDisposable
{
    public const string Repository = "altivy-it/PocketRelay";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public GitHubReleaseSource()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"pocket-relay/{ProductVersion.Current}");
    }

    public void Dispose() => _http.Dispose();

    public async Task<ReleaseInfo> GetAsync(string? tag, CancellationToken cancellationToken)
    {
        var path = tag is null ? "releases/latest" : $"releases/tags/{Uri.EscapeDataString(tag)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"https://api.github.com/repos/{Repository}/{path}"));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        // Sem token, a API aceita 60 consultas por hora por IP (compartilhado atrás de NAT ou proxy).
        var token = Environment.GetEnvironmentVariable("GH_TOKEN") is { Length: > 0 } ghToken ? ghToken : Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var limited = response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.FirstOrDefault() == "0";
            throw new InvalidOperationException(limited
                ? "Limite de consultas da API do GitHub atingido para este IP. Tente mais tarde ou defina GH_TOKEN."
                : $"Release {tag ?? "mais recente"} não encontrada em {Repository} (HTTP {(int)response.StatusCode}).");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var assets = root.GetProperty("assets").EnumerateArray().ToDictionary(
            asset => asset.GetProperty("name").GetString() ?? string.Empty,
            asset => new Uri(asset.GetProperty("browser_download_url").GetString() ?? throw new InvalidOperationException("Asset sem URL.")),
            StringComparer.Ordinal);
        return new ReleaseInfo(root.GetProperty("tag_name").GetString() ?? throw new InvalidOperationException("Release sem tag."), assets);
    }

    public async Task DownloadAsync(Uri url, string destination, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        _ = response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = File.Create(destination);
        await source.CopyToAsync(target, cancellationToken);
    }
}

/// <summary>
/// Baixa, confere e instala versões em <c>~/.local/lib/pocketrelay/&lt;versão&gt;</c> e troca o link
/// <c>current</c>. Nada é ativado sem o SHA-256 do <c>SHA256SUMS</c> conferido; com o <c>gh</c>
/// instalado, a atestação de proveniência também precisa passar.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class PackageInstaller(InstallLayout layout, IReleaseSource releases, IProcessRunner runner, TextWriter output)
{
    public const string ChecksumsAsset = "SHA256SUMS";

    public static string PackageAsset(string rid) => $"pocket-relay-{rid}.tar.gz";

    /// <summary>Baixa e instala a versão da release (sem ativar); devolve a versão.</summary>
    public async Task<string> InstallReleaseAsync(ReleaseInfo release, string rid, CancellationToken cancellationToken)
    {
        var version = release.Version;
        if (layout.InstalledVersions().Contains(version, StringComparer.Ordinal))
        {
            await output.WriteLineAsync($"Versão {version} já instalada em {layout.VersionDirectory(version)}.");
            return version;
        }

        var asset = PackageAsset(rid);
        if (!release.Assets.TryGetValue(asset, out var packageUrl) || !release.Assets.TryGetValue(ChecksumsAsset, out var checksumsUrl))
            throw new InvalidOperationException($"A release {release.Tag} não tem {asset} e {ChecksumsAsset}.");

        PrivateFiles.EnsureDirectory(layout.LibraryDirectory);
        var download = Path.Combine(layout.LibraryDirectory, $".download-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(download, PrivateFiles.PrivateDirectory);
        try
        {
            var package = Path.Combine(download, asset);
            var checksums = Path.Combine(download, ChecksumsAsset);
            await output.WriteLineAsync($"Baixando {asset} de {release.Tag}...");
            await releases.DownloadAsync(packageUrl, package, cancellationToken);
            await releases.DownloadAsync(checksumsUrl, checksums, cancellationToken);
            await VerifyChecksumAsync(package, checksums, cancellationToken);
            await VerifyAttestationAsync(package, cancellationToken);
            await ExtractAsync(package, version, cancellationToken);
            return version;
        }
        finally
        {
            Directory.Delete(download, recursive: true);
        }
    }

    /// <summary>Copia o pacote em execução (extraído fora de <c>~/.local/lib</c>) para a pasta da versão.</summary>
    public void InstallRunningPackage(string version)
    {
        var target = layout.VersionDirectory(version);
        if (Directory.Exists(target))
            return;

        PrivateFiles.EnsureDirectory(layout.LibraryDirectory);
        var temporary = Path.Combine(layout.LibraryDirectory, $".{version}.{Guid.NewGuid():N}.tmp");
        CopyDirectory(layout.PackageDirectory, temporary);
        Directory.Move(temporary, target);
    }

    /// <summary>Aponta <c>current</c> para a versão (link relativo, troca atômica).</summary>
    public void Activate(string version)
    {
        if (!Directory.Exists(layout.VersionDirectory(version)))
            throw new InvalidOperationException($"Versão {version} não está instalada.");

        PrivateFiles.ReplaceSymbolicLink(layout.CurrentLink, version);
    }

    internal static async Task VerifyChecksumAsync(string package, string checksums, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(package);
        var expected = (await File.ReadAllLinesAsync(checksums, cancellationToken))
            .Select(line => line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length == 2 && parts[1].TrimStart('*').Trim() == name)
            .Select(parts => parts[0].ToUpperInvariant())
            .FirstOrDefault() ?? throw new InvalidOperationException($"{name} não consta no {ChecksumsAsset}.");

        await using var stream = File.OpenRead(package);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"SHA-256 de {name} não confere com o {ChecksumsAsset}: o download foi alterado ou corrompido.");
    }

    private async Task VerifyAttestationAsync(string package, CancellationToken cancellationToken)
    {
        if (runner.Find("gh") is not { } gh)
        {
            await output.WriteLineAsync($"SHA-256 conferido. Sem o gh no PATH, a atestação não foi verificada (gh attestation verify ... -R {GitHubReleaseSource.Repository}).");
            return;
        }

        if (!(await runner.RunAsync(gh, ["auth", "status"], cancellationToken)).Succeeded)
        {
            await output.WriteLineAsync("SHA-256 conferido. O gh não está autenticado (gh auth login), então a atestação não foi verificada.");
            return;
        }

        var result = await runner.RunAsync(gh, ["attestation", "verify", package, "-R", GitHubReleaseSource.Repository], cancellationToken);
        if (!result.Succeeded)
            throw new InvalidOperationException($"A atestação de {Path.GetFileName(package)} não foi verificada pelo gh: {result.Error.Trim()}");

        await output.WriteLineAsync("SHA-256 e atestação de proveniência do GitHub conferidos.");
    }

    private async Task ExtractAsync(string package, string version, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(layout.LibraryDirectory, $".{version}.{Guid.NewGuid():N}.tmp");
        _ = Directory.CreateDirectory(temporary, PrivateFiles.PrivateDirectory | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        try
        {
            await using (var file = File.OpenRead(package))
            await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            {
                await TarFile.ExtractToDirectoryAsync(gzip, temporary, overwriteFiles: false, cancellationToken);
            }

            if (!File.Exists(Path.Combine(temporary, InstallLayout.HostExecutable)))
                throw new InvalidOperationException($"Pacote sem {InstallLayout.HostExecutable}.");

            Directory.Move(temporary, layout.VersionDirectory(version));
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, recursive: true);
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        _ = Directory.CreateDirectory(target);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            _ = Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            File.Copy(file, destination);
            File.SetUnixFileMode(destination, File.GetUnixFileMode(file));
        }
    }
}
