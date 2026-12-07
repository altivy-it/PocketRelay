using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Application.Configuration;

/// <summary>
/// Recusa configuracoes que exporiam o Agent Host fora do loopback, enviariam dados
/// por HTTP sem TLS ou aceitariam respondentes nao identificados.
/// </summary>
internal sealed partial class RelayOptionsValidator : IValidateOptions<RelayOptions>
{
    private const string ChatChannelPrefix = "ahp-chat:/";

    /// <summary>Nome usado pela fonte do <c>--probe-teams</c>.</summary>
    internal const string ReservedSourceName = "relay-probe";

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex SourceNamePattern();

    public ValidateOptionsResult Validate(string? name, RelayOptions options)
    {
        var failures = new List<string>();
        if (options.Agents.Count > 0 && options.Sources.Count > 0)
            failures.Add("Use somente Agents: Sources e o nome antigo da mesma lista.");

        ValidateSources(options.EffectiveAgents(), options.UsesLegacySources ? "Sources" : "Agents", failures);
        ValidateChannels(options.EffectiveChannels(), failures);
        if (options.AgentHostSource() is not null)
            ValidateAgentHost(options.AgentHost, failures);

        if (options.EffectiveAgents().Any(source => source.Enabled && string.Equals(source.Type, SourceTypes.ClaudeCode, StringComparison.Ordinal)))
            ValidateClaudeCode(options.ClaudeCode, failures);

        ValidateGeneral(options, failures);

        if (!options.DryRun)
        {
            ValidateWorkflow(options.Workflow, failures);
            ValidateResponder(options.Responder, failures);
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    internal static bool IsLoopbackWebSocket(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme != Uri.UriSchemeWs && uri.Scheme != Uri.UriSchemeWss)
            return false;

        if (uri.UserInfo.Length != 0 || uri.Query.Length != 0)
            return false;

        return uri.IsLoopback || (IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address));
    }

    private static void ValidateSources(IReadOnlyList<SourceOptions> sources, string key, List<string> failures)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            if (!SourceNamePattern().IsMatch(source.Name) || string.Equals(source.Name, ReservedSourceName, StringComparison.Ordinal))
                failures.Add($"{key}: nome '{source.Name}' invalido (minusculas, numeros e hifen, ate 40 caracteres; '{ReservedSourceName}' e reservado).");
            else if (!names.Add(source.Name))
                failures.Add($"{key}: nome '{source.Name}' repetido.");

            if (!SourceTypes.Known.Contains(source.Type, StringComparer.Ordinal))
                failures.Add($"{key}:{source.Name}: tipo '{source.Type}' desconhecido ({string.Join(", ", SourceTypes.Known)}).");
            else if (source.Enabled && !SourceTypes.Implemented.Contains(source.Type, StringComparer.Ordinal))
                failures.Add($"{key}:{source.Name}: o tipo '{source.Type}' ainda nao esta implementado nesta versao; use Enabled=false.");
        }

        if (sources.Count(source => string.Equals(source.Type, SourceTypes.AgentHost, StringComparison.Ordinal)) > 1)
            failures.Add($"{key}: somente uma fonte agent-host e suportada.");

        if (sources.Count(source => string.Equals(source.Type, SourceTypes.ClaudeHooks, StringComparison.Ordinal)) > 1)
            failures.Add($"{key}: somente uma fonte claude-hooks e suportada.");

        if (!sources.Any(source => source.Enabled))
            failures.Add($"{key}: habilite pelo menos uma fonte.");
    }

    private static void ValidateChannels(IReadOnlyList<ChannelOptions> channels, List<string> failures)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var channel in channels)
        {
            if (!SourceNamePattern().IsMatch(channel.Name))
                failures.Add($"Channels: nome '{channel.Name}' invalido (minusculas, numeros e hifen, ate 40 caracteres).");
            else if (!names.Add(channel.Name))
                failures.Add($"Channels: nome '{channel.Name}' repetido.");

            if (!ChannelTypes.Known.Contains(channel.Type, StringComparer.Ordinal))
                failures.Add($"Channels:{channel.Name}: tipo '{channel.Type}' desconhecido ({string.Join(", ", ChannelTypes.Known)}).");
            else if (channel.Enabled && !ChannelTypes.Implemented.Contains(channel.Type, StringComparer.Ordinal))
                failures.Add($"Channels:{channel.Name}: o tipo '{channel.Type}' ainda nao esta implementado nesta versao; use Enabled=false.");
        }

        if (channels.Count(channel => string.Equals(channel.Type, ChannelTypes.TeamsWorkflow, StringComparison.Ordinal)) > 1)
            failures.Add("Channels: somente um canal teams-workflow e suportado.");

        if (!channels.Any(channel => channel.Enabled))
            failures.Add("Channels: habilite pelo menos um canal.");
    }

    private static void ValidateAgentHost(AgentHostOptions agentHost, List<string> failures)
    {
        if (!IsLoopbackWebSocket(agentHost.Endpoint))
            failures.Add("AgentHost:Endpoint deve ser ws/wss em loopback, sem userinfo ou query.");

        if (string.IsNullOrWhiteSpace(agentHost.TokenFile))
            failures.Add("AgentHost:TokenFile e obrigatorio.");

        // Opcional: sem ele, os chats são escolhidos pelo canal (/chats e /conectar).
        if (agentHost.ChatChannel.Length > 0
            && (!agentHost.ChatChannel.StartsWith(ChatChannelPrefix, StringComparison.Ordinal)
                || agentHost.ChatChannel.Length == ChatChannelPrefix.Length))
            failures.Add("AgentHost:ChatChannel, quando informado, deve referenciar o chat existente (ahp-chat:/<id>).");

        if (agentHost.EchoTimeout <= TimeSpan.Zero || agentHost.ReconnectDelay <= TimeSpan.Zero)
            failures.Add("AgentHost:EchoTimeout e AgentHost:ReconnectDelay devem ser positivos.");
    }

    private static void ValidateClaudeCode(ClaudeCodeOptions claude, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(claude.Executable))
            failures.Add("ClaudeCode:Executable e obrigatorio.");

        if (claude.SettingSources.Split(',').Any(source => source is not ("user" or "project" or "local")))
            failures.Add("ClaudeCode:SettingSources aceita somente user, project e local, separados por virgula.");

        if (claude.StartTimeout <= TimeSpan.Zero || claude.StopTimeout <= TimeSpan.Zero)
            failures.Add("ClaudeCode:StartTimeout e ClaudeCode:StopTimeout devem ser positivos.");
    }

    private static void ValidateGeneral(RelayOptions options, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(options.CorrelationKeyFile))
            failures.Add("CorrelationKeyFile e obrigatorio.");

        if (options.RequestTimeToLive < TimeSpan.FromMinutes(1) || options.RequestTimeToLive > TimeSpan.FromHours(1))
            failures.Add("RequestTimeToLive deve ficar entre 1 e 60 minutos.");

        if (options.Cards.MaxCardBytes is < 4_000 or > 27_000)
            failures.Add("Cards:MaxCardBytes deve ficar entre 4000 e 27000.");

        if (!string.IsNullOrWhiteSpace(options.Persistence.DatabaseFile) && !Path.IsPathRooted(options.Persistence.DatabaseFile))
            failures.Add("Persistence:DatabaseFile deve ser um caminho absoluto.");

        ValidateOperation(options, failures);
        if (options.Cards.Continuation && !options.Workflow.InfoBranch)
            failures.Add("Cards:Continuation exige Workflow:InfoBranch=true (ramo relay.kind=info no Workflow).");

        if (options.Workflow.ComposerTimeToLive < TimeSpan.FromMinutes(5) || options.Workflow.ComposerTimeToLive > TimeSpan.FromDays(7))
            failures.Add("Workflow:ComposerTimeToLive deve ficar entre 5 minutos e 7 dias.");

        if (options.EffectiveAgents().Any(source => source.Enabled && source.Type == SourceTypes.Acp && source.CommandLine().Count == 0))
            failures.Add("Agents: agente acp sem Command.");

        if (options.Acp.StartTimeout <= TimeSpan.Zero || options.Acp.StopTimeout <= TimeSpan.Zero)
            failures.Add("Acp:StartTimeout e Acp:StopTimeout devem ser positivos.");

        if (options.Identity.PairingCodeTimeToLive < TimeSpan.FromMinutes(1) || options.Identity.PairingCodeTimeToLive > TimeSpan.FromHours(1))
            failures.Add("Identity:PairingCodeTimeToLive deve ficar entre 1 e 60 minutos.");

        if (!string.IsNullOrWhiteSpace(options.Hooks.SocketPath) && !Path.IsPathRooted(options.Hooks.SocketPath))
            failures.Add("Hooks:SocketPath deve ser um caminho absoluto.");

        if (options.Sessions.AllowedRoots.Any(root => !Path.IsPathRooted(root)))
            failures.Add("Sessions:AllowedRoots deve conter somente caminhos absolutos.");
    }

    /// <summary>Saúde e log do serviço (S7-01, S7-02).</summary>
    private static void ValidateOperation(RelayOptions options, List<string> failures)
    {
        if (!string.IsNullOrWhiteSpace(options.Health.File) && !Path.IsPathRooted(options.Health.File))
            failures.Add("Health:File deve ser um caminho absoluto.");

        if (options.Health.Interval < TimeSpan.FromSeconds(5) || options.Health.Interval > TimeSpan.FromMinutes(5))
            failures.Add("Health:Interval deve ficar entre 5 segundos e 5 minutos.");

        if (!string.IsNullOrWhiteSpace(options.Logs.File) && !Path.IsPathRooted(options.Logs.File))
            failures.Add("Logs:File deve ser um caminho absoluto.");

        if (options.Logs.MaxBytes < 1024 * 1024 || options.Logs.Keep is < 1 or > 20)
            failures.Add("Logs:MaxBytes deve ser de ao menos 1 MiB e Logs:Keep entre 1 e 20.");
    }

    private static void ValidateWorkflow(WorkflowOptions workflow, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(workflow.WebhookUrlFile))
            failures.Add("Workflow:WebhookUrlFile e obrigatorio fora de DryRun.");

        if (string.IsNullOrWhiteSpace(workflow.AllowedHost))
            failures.Add("Workflow:AllowedHost e obrigatorio fora de DryRun.");

        var isBearer = string.Equals(workflow.AuthMode, WorkflowAuthModes.Bearer, StringComparison.Ordinal);
        var isUrlSecret = string.Equals(workflow.AuthMode, WorkflowAuthModes.UrlSecret, StringComparison.Ordinal);
        if (!isBearer && !isUrlSecret)
            failures.Add("Workflow:AuthMode deve ser 'bearer' ou 'url-secret'.");

        if (isBearer && string.IsNullOrWhiteSpace(workflow.BearerTokenFile))
            failures.Add("Workflow:BearerTokenFile e obrigatorio no modo bearer.");

        if (workflow.PollInterval < TimeSpan.FromSeconds(2))
            failures.Add("Workflow:PollInterval deve ser de pelo menos 2 segundos.");
    }

    private static void ValidateResponder(ResponderOptions responder, List<string> failures)
    {
        if (!Guid.TryParse(responder.AllowedObjectId, out _))
            failures.Add("Responder:AllowedObjectId deve ser o object ID Entra do respondente autorizado.");

        if (!Guid.TryParse(responder.AllowedTenantId, out _))
            failures.Add("Responder:AllowedTenantId deve ser o tenant ID Entra autorizado.");
    }
}
