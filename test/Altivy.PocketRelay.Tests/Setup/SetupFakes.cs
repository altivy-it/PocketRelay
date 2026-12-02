using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Altivy.PocketRelay.Host.Setup;

namespace Altivy.PocketRelay.Tests.Setup;

/// <summary>Programas externos falsos: <c>Find</c> por nome e respostas por executável e argumentos.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class FakeProcessRunner : IProcessRunner
{
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);

    public List<string> Calls { get; } = [];

    /// <summary>Resposta para uma chamada (<c>nome arg1 arg2...</c>); <c>null</c> cai no padrão (saída vazia, código 0).</summary>
    public Func<string, ProcessResult?> Handler { get; set; } = _ => null;

    public FakeProcessRunner With(params string[] names)
    {
        foreach (var name in names)
            _paths[name] = $"/usr/bin/{name}";

        return this;
    }

    public string? Find(string name) => _paths.TryGetValue(Path.GetFileName(name), out var path) ? path : null;

    public Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken, bool passthrough = false, string? workingDirectory = null)
    {
        var call = string.Join(' ', [Path.GetFileName(executable), .. arguments]);
        Calls.Add(call);
        return Task.FromResult(Handler(call) ?? new ProcessResult(0, string.Empty, string.Empty));
    }
}

/// <summary>Releases servidas de pacotes gerados nos testes.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class FakeReleaseSource(string folder) : IReleaseSource
{
    private readonly Dictionary<string, ReleaseInfo> _releases = new(StringComparer.Ordinal);

    public ReleaseInfo? Latest { get; private set; }

    /// <summary>Gera <c>pocket-relay-&lt;rid&gt;.tar.gz</c> e o <c>SHA256SUMS</c> de uma versão.</summary>
    public ReleaseInfo Publish(string version, bool latest = true, bool corruptChecksum = false, string? unit = null)
    {
        var release = Path.Combine(folder, version);
        var content = Path.Combine(release, "content");
        SetupTestPackage.Create(content, unit);
        var asset = Path.Combine(release, PackageInstaller.PackageAsset(ProductVersion.Rid));
        using (var file = File.Create(asset))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
        {
            TarFile.CreateFromDirectory(content, gzip, includeBaseDirectory: false);
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(asset)));
        File.WriteAllText(Path.Combine(release, PackageInstaller.ChecksumsAsset), $"{(corruptChecksum ? new string('0', 64) : hash)}  {Path.GetFileName(asset)}\n");
        var info = new ReleaseInfo($"v{version}", new Dictionary<string, Uri>
        {
            [Path.GetFileName(asset)] = new Uri(asset),
            [PackageInstaller.ChecksumsAsset] = new Uri(Path.Combine(release, PackageInstaller.ChecksumsAsset)),
        });
        _releases[info.Tag] = info;
        if (latest)
            Latest = info;

        return info;
    }

    public Task<ReleaseInfo> GetAsync(string? tag, CancellationToken cancellationToken) =>
        tag is null
            ? Task.FromResult(Latest ?? throw new InvalidOperationException("Sem release."))
            : _releases.TryGetValue(tag, out var release) ? Task.FromResult(release) : throw new InvalidOperationException($"Release {tag} não encontrada.");

    public Task DownloadAsync(Uri url, string destination, CancellationToken cancellationToken)
    {
        File.Copy(url.LocalPath, destination);
        return Task.CompletedTask;
    }
}

/// <summary>Conteúdo mínimo de um pacote: executáveis, unidade systemd e exemplo de configuração.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class SetupTestPackage
{
    public const string Example = """
        # Exemplo comentado
        RELAY_Relay__DryRun=false
        RELAY_Relay__CorrelationKeyFile=/home/<usuario>/.config/relay/correlation.key
        RELAY_Relay__Workflow__AllowedHost=<hostname-do-trigger>
        RELAY_Relay__Agents__0__Name=claude
        RELAY_Relay__Agents__0__Type=claude-code
        #RELAY_Relay__Sessions__AllowedRoots__0=/home/<usuario>/projetos
        """;

    public const string Unit = "[Service]\nExecStart=%h/.local/lib/pocketrelay/current/Altivy.PocketRelay.Host\n";

    public static void Create(string folder, string? unit = null)
    {
        _ = Directory.CreateDirectory(Path.Combine(folder, "systemd"));
        foreach (var executable in new[] { InstallLayout.HostExecutable, InstallLayout.HookExecutable })
        {
            var path = Path.Combine(folder, executable);
            File.WriteAllText(path, "#!/bin/sh\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        File.WriteAllText(Path.Combine(folder, "systemd", InstallLayout.UnitName), unit ?? Unit);
        File.WriteAllText(Path.Combine(folder, "relay.env.example"), Example);
    }
}

/// <summary>HOME temporário, pacote extraído fora dele e os dublês de um subcomando.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class SetupSandbox : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pocketrelay-setup-");

    public SetupSandbox()
    {
        Home = Path.Combine(_root.FullName, "home");
        Package = Path.Combine(_root.FullName, "pacote");
        Projects = Path.Combine(Home, "projetos");
        _ = Directory.CreateDirectory(Projects);
        SetupTestPackage.Create(Package);
        Releases = new FakeReleaseSource(Path.Combine(_root.FullName, "releases"));
        _ = Runner.With("systemctl", "loginctl", "claude", "id");
        Runner.Handler = DefaultHandler;
    }

    public string Home { get; }

    public string Package { get; }

    public string Projects { get; }

    public FakeProcessRunner Runner { get; } = new();

    public FakeReleaseSource Releases { get; }

    public StringWriter Output { get; } = new();

    public StringWriter Error { get; } = new();

    /// <summary>O serviço "inicia": cada start/restart grava <c>Relay iniciado</c> no log.</summary>
    public bool ServiceStarts { get; set; } = true;

    public string ServiceState { get; set; } = "active";

    public InstallLayout Layout => new(Home, Package);

    public string Root => _root.FullName;

    public SetupContext Context(IReadOnlyDictionary<string, string>? answers = null, InstallLayout? layout = null) =>
        new(layout ?? Layout, new SetupAnswers(answers ?? new Dictionary<string, string>(), Output), Runner, Releases, TimeProvider.System, Error)
        {
            StartTimeout = TimeSpan.FromSeconds(2),
            MinimumManagedVersion = MinimumManagedVersion,
        };

    /// <summary>Nos testes, a versão de desenvolvimento conta como gerenciada.</summary>
    public string MinimumManagedVersion { get; set; } = "0.0.0";

    /// <summary>Arquivo privado (chmod 600) com um secret de resposta.</summary>
    public string SecretFile(string name, string content)
    {
        var path = Path.Combine(_root.FullName, name);
        File.WriteAllText(path, content);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    public Dictionary<string, string> ServiceAnswers() => new()
    {
        ["POCKETRELAY_MODE"] = "service",
        ["POCKETRELAY_WORKFLOW_URL_FILE"] = SecretFile("workflow-url", "https://prod-01.example.test/workflows/abc/triggers/manual/paths/invoke?api-version=1&sig=segredo\n"),
        ["POCKETRELAY_OBJECT_ID"] = TestData.ObjectId,
        ["POCKETRELAY_TENANT_ID"] = TestData.TenantId,
        ["POCKETRELAY_AGENT_CLAUDE"] = "true",
        ["POCKETRELAY_PROJECTS_DIR"] = Projects,
        ["POCKETRELAY_PROBE_TEAMS"] = "false",
    };

    public void Dispose()
    {
        Output.Dispose();
        Error.Dispose();
        _root.Delete(recursive: true);
    }

    private ProcessResult? DefaultHandler(string call)
    {
        if (call.StartsWith("systemctl --user restart", StringComparison.Ordinal))
        {
            if (ServiceStarts)
            {
                _ = Directory.CreateDirectory(Layout.StateDirectory);
                File.AppendAllText(Layout.LogFile, "info: Relay[2001]\n      Relay iniciado (DryRun=False, agentes: claude, canais: teams).\n");
            }

            return null;
        }

        return call switch
        {
            "systemctl --user is-active pocket-relay.service" => new ProcessResult(ServiceStarts ? 0 : 3, ServiceStarts ? ServiceState : "failed", string.Empty),
            "systemctl --user is-enabled pocket-relay.service" => new ProcessResult(0, "enabled", string.Empty),
            "claude --version" => new ProcessResult(0, "2.1.332 (Claude Code)", string.Empty),
            "id -u" => new ProcessResult(0, "1000", string.Empty),
            "id -g" => new ProcessResult(0, "1000", string.Empty),
            _ when call.StartsWith("loginctl show-user", StringComparison.Ordinal) => new ProcessResult(0, "yes", string.Empty),
            _ => null,
        };
    }
}
