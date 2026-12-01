using Altivy.PocketRelay.Agents.ClaudeCode;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Host.Diagnostics;

/// <summary>
/// Modo <c>--probe-claude &lt;pasta&gt; [--approve]</c>: confere o conector <c>claude-code</c> com o CLI real,
/// sem Teams. Pede ao agente que crie um arquivo, mostra os eventos e responde ao pedido de
/// permissao no terminal: recusa por padrao, aprova com <c>--approve</c>.
/// </summary>
internal static class ClaudeProbeCommand
{
    public const string Switch = "--probe-claude";
    public const string ApproveSwitch = "--approve";
    internal const string ProbeFile = "pocket-relay-probe.txt";
    internal const string Prompt =
        $"Crie o arquivo {ProbeFile} nesta pasta com o conteudo ok usando a ferramenta Write e depois responda apenas: feito.";

    private static readonly TimeSpan s_turnTimeout = TimeSpan.FromMinutes(3);

    public static bool IsRequested(string[] args) => args.Contains(Switch, StringComparer.Ordinal);

    /// <returns><c>0</c> quando houve pedido de permissao e fim de turno, <c>1</c> em falha, <c>2</c> em uso incorreto.</returns>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var index = Array.IndexOf(args, Switch);
        if (index + 1 >= args.Length || !Directory.Exists(args[index + 1]))
        {
            await error.WriteLineAsync($"Uso: {Switch} <pasta-existente> [{ApproveSwitch}]");
            return 2;
        }

        var folder = Path.GetFullPath(args[index + 1]);
        var approve = args.Contains(ApproveSwitch, StringComparer.Ordinal);
        var builder = PocketRelayServiceRegistration.CreateBuilder([.. args.Where(arg => arg is not (Switch or ApproveSwitch) && arg != args[index + 1])]);
        var claude = builder.Configuration.GetSection($"{RelayOptions.SectionName}:ClaudeCode").Get<ClaudeCodeOptions>() ?? new ClaudeCodeOptions();
        using var host = builder.Build();
        var bus = new ConversationBus();
        var runtime = new ClaudeCodeRuntime(
            new AgentProcessFactory(host.Services.GetRequiredService<ILoggerFactory>()),
            bus,
            TimeProvider.System,
            claude,
            s_turnTimeout,
            host.Services.GetRequiredService<ILoggerFactory>());
        await using var connector = new ClaudeCodeConnector("probe", runtime);
        return await RunSessionAsync(connector, connector, bus, folder, approve, output, error, cancellationToken);
    }

    /// <summary>Sessão real com o agente: pede o arquivo de prova, responde à permissão e mostra os eventos.</summary>
    internal static async Task<int> RunSessionAsync(
        IConversationalAgent connector,
        IInteractionSource source,
        ConversationBus bus,
        string folder,
        bool approve,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        var session = AgentSession.Create(connector.Name, folder, DateTimeOffset.UtcNow);
        try
        {
            var agentSessionId = await connector.StartAsync(new StartSessionRequest(session.Id, folder), cancellationToken);
            session = session with { AgentSessionId = agentSessionId };
            await output.WriteLineAsync($"Sessao iniciada em {folder} (id no agente: {agentSessionId}).");
            await connector.SendAsync(session, new UserMessage(session.Id, DateTimeOffset.UtcNow, Prompt, new ChannelIdentity("probe", "probe")), cancellationToken);
            var asked = await FollowTurnAsync(source, bus, approve, output, cancellationToken);
            await connector.StopAsync(session, cancellationToken);
            await output.WriteLineAsync($"Para continuar no terminal: {connector.TerminalCommand(session)}");
            if (!asked)
                await error.WriteLineAsync("Nenhum pedido de permissao chegou: confira as regras de permissao do agente e da pasta.");

            return asked ? 0 : 1;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            await error.WriteLineAsync($"Falha na prova do agente: {exception.Message}");
            return 1;
        }
    }

    private static async Task<bool> FollowTurnAsync(IInteractionSource connector, ConversationBus bus, bool approve, TextWriter output, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(s_turnTimeout);
        var asked = false;
        await foreach (var conversationEvent in bus.Reader.ReadAllAsync(deadline.Token))
        {
            await output.WriteLineAsync(Describe(conversationEvent));
            switch (conversationEvent)
            {
                case PermissionRequest permission:
                    asked = true;
                    var decision = approve ? InteractionDecisions.Approve : InteractionDecisions.Deny;
                    var status = await connector.ResolveAsync(permission.Interaction, new InteractionAnswer(decision, null), cancellationToken);
                    await output.WriteLineAsync($"  -> resposta {decision}: {status}");
                    break;
                case TurnCompleted or AgentError:
                    return asked;
                default:
                    break;
            }
        }

        return asked;
    }

    internal static string Describe(ConversationEvent conversationEvent) => conversationEvent switch
    {
        PermissionRequest permission => $"[permissao] {permission.Interaction.Title}: {permission.Interaction.Message}",
        ToolActivity tool => $"[ferramenta {tool.Status}] {tool.ToolName}: {tool.Detail}",
        AgentText text => $"[texto{(text.Final ? " final" : string.Empty)}] {text.Text}",
        TurnCompleted turn => (turn.FinalText is null ? string.Empty : $"[resposta] {turn.FinalText}{Environment.NewLine}")
            + $"[fim do turno] {turn.Duration?.TotalSeconds:0.0} s" + (turn.CostUsd is { } cost ? $", US$ {cost:0.0000}" : string.Empty),
        RelayNotice notice => $"[relay] {notice.Text}",
        AgentError failure => $"[erro] {failure.Message}",
        _ => $"[{conversationEvent.GetType().Name}]",
    };
}
