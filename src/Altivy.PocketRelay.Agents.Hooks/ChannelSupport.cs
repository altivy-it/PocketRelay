using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altivy.PocketRelay.Agents.Hooks;

/// <summary>Se os channels do Claude Code entregam mensagens nesta conta, e por quê.</summary>
/// <param name="Available">Mensagens do canal chegam à sessão aberta com o channel.</param>
/// <param name="Reason">Motivo curto, mostrado no canal (<c>/status</c>, <c>/chats</c>).</param>
internal sealed record ChannelSupport(bool Available, string Reason);

/// <summary>Descobre, sem abrir sessão, se channels está liberado (o evento perdido não dá erro).</summary>
internal interface IChannelSupportProbe
{
    ValueTask<ChannelSupport> GetAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Regra da S3-10: lê <c>claude auth status --json</c> e as configurações gerenciadas em vigor
/// (<c>/etc/claude-code/managed-settings.json</c>, <c>managed-settings.d/</c> e o cache da organização em
/// <c>~/.claude/remote-settings.json</c>). Conta Team/Enterprise exige <c>channelsEnabled: true</c>; conta
/// pessoal passa; na dúvida, recuo. O resultado fica em cache por alguns minutos.
/// </summary>
internal sealed partial class ClaudeChannelSupportProbe(
    string claudeExecutable,
    string home,
    TimeProvider timeProvider,
    ILogger<ClaudeChannelSupportProbe> logger) : IChannelSupportProbe, IDisposable
{
    internal const string ManagedFolder = "/etc/claude-code";
    private static readonly TimeSpan s_cacheFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan s_authTimeout = TimeSpan.FromSeconds(20);
    private static readonly string[] s_organizationPlans = ["team", "enterprise"];

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ILogger<ClaudeChannelSupportProbe> _logger = logger;
    private (ChannelSupport Support, DateTimeOffset At)? _cached;

    public async ValueTask<ChannelSupport> GetAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_cached is { } cached && timeProvider.GetUtcNow() - cached.At < s_cacheFor)
                return cached.Support;

            var (enabled, managed) = ReadManagedSettings(ManagedFolder, Path.Combine(home, ".claude", "remote-settings.json"));
            var support = Evaluate(await ReadAuthStatusAsync(cancellationToken), enabled, managed);
            _cached = (support, timeProvider.GetUtcNow());
            LogSupport(support.Available, support.Reason);
            return support;
        }
        finally
        {
            _ = _lock.Release();
        }
    }

    /// <summary>Aplica a regra ao <c>auth status</c> e às configurações gerenciadas.</summary>
    /// <param name="auth">Saída de <c>claude auth status --json</c>, ou <see langword="null"/> quando não deu para ler.</param>
    /// <param name="channelsEnabled">Algum arquivo de configuração gerenciada liga <c>channelsEnabled</c>.</param>
    /// <param name="managedSettings">Há configuração gerenciada com conteúdo (algum arquivo não vazio).</param>
    internal static ChannelSupport Evaluate(JsonObject? auth, bool channelsEnabled, bool managedSettings)
    {
        if (auth is null)
            return new ChannelSupport(false, "não foi possível ler o login do Claude Code (claude auth status)");

        if (auth["loggedIn"] is JsonValue logged && logged.TryGetValue<bool>(out var loggedIn) && !loggedIn)
            return new ChannelSupport(false, "o Claude Code está sem login");

        if (Text(auth, "apiProvider") is { } provider && provider != "firstParty")
            return new ChannelSupport(false, $"channels não existe com o provedor {provider}");

        if (Text(auth, "authMethod") == "claude.ai")
        {
            var plan = Text(auth, "subscriptionType") ?? "pessoal";
            if (!s_organizationPlans.Contains(plan, StringComparer.OrdinalIgnoreCase))
                return new ChannelSupport(true, $"conta {plan}");

            return channelsEnabled
                ? new ChannelSupport(true, $"conta {plan} com channelsEnabled")
                : new ChannelSupport(false, $"a organização (conta {plan}) não ligou channels (channelsEnabled)");
        }

        return managedSettings && !channelsEnabled
            ? new ChannelSupport(false, "as configurações gerenciadas não ligam channels (channelsEnabled)")
            : new ChannelSupport(true, "chave do Console");
    }

    /// <summary>Procura <c>channelsEnabled: true</c> nos arquivos gerenciados; arquivos ilegíveis contam como ausentes.</summary>
    internal static (bool ChannelsEnabled, bool ManagedSettings) ReadManagedSettings(string managedFolder, string remoteSettings)
    {
        var files = new List<string> { Path.Combine(managedFolder, "managed-settings.json"), remoteSettings };
        var dropIns = Path.Combine(managedFolder, "managed-settings.d");
        if (Directory.Exists(dropIns))
            files.AddRange(Directory.EnumerateFiles(dropIns, "*.json").Order(StringComparer.Ordinal));

        var (enabled, managed) = (false, false);
        foreach (var file in files)
        {
            if (ReadObject(file) is not { Count: > 0 } settings)
                continue;

            managed = true;
            enabled |= settings["channelsEnabled"] is JsonValue value && value.TryGetValue<bool>(out var on) && on;
        }

        return (enabled, managed);
    }

    private async Task<JsonObject?> ReadAuthStatusAsync(CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(claudeExecutable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "auth", "status", "--json" })
            start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(s_authTimeout);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            _ = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                LogAuthFailed("timeout");
                return null;
            }

            return JsonNode.Parse(await output) as JsonObject;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or JsonException or IOException)
        {
            LogAuthFailed(exception.GetType().Name);
            return null;
        }
    }

    private static JsonObject? ReadObject(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject json, string property) =>
        json[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public void Dispose() => _lock.Dispose();

    [LoggerMessage(EventId = 3221, Level = LogLevel.Information, Message = "Channels do Claude Code: disponível={Available} ({Reason}).")]
    private partial void LogSupport(bool available, string reason);

    [LoggerMessage(EventId = 3222, Level = LogLevel.Warning, Message = "Não foi possível ler claude auth status ({Reason}); channels fica no recuo.")]
    private partial void LogAuthFailed(string reason);
}
