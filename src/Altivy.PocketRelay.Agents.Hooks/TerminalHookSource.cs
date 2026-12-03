using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;

namespace Altivy.PocketRelay.Agents.Hooks;

/// <summary>
/// Fonte <c>claude-hooks</c>: sessões do Claude Code abertas fora do Relay (terminal, <c>--bg</c>)
/// entregam avisos e pedidos de permissão pelos hooks. Só age com o modo ausente ligado; fora dele,
/// tudo fica no terminal. Sem decisão no prazo, o pedido volta para o terminal (nunca aprova sozinho).
/// Sessões abertas com o channel do Pocket Relay também conversam pelo canal (TerminalHookSource.Channels.cs).
/// </summary>
internal sealed partial class TerminalHookSource(
    string name,
    IPresenceState presence,
    IConversationBus bus,
    TimeProvider timeProvider,
    TimeSpan requestTimeToLive,
    ILogger<TerminalHookSource> logger,
    IChannelSupportProbe channelSupport) : IInteractionSource
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pending = new(StringComparer.Ordinal);
    private readonly ILogger<TerminalHookSource> _logger = logger;
    private readonly IChannelSupportProbe _channelSupport = channelSupport;

    public string Name => name;

    public string Type => SourceTypes.ClaudeHooks;

    public AgentCapabilities Capabilities => AgentCapabilities.Approvals | AgentCapabilities.Notifications | AgentCapabilities.Conversation;

    public bool IsPending(PendingInteraction interaction) => IsChannelPending(interaction) || _pending.ContainsKey(interaction.Id);

    public async Task<DispatchStatus> ResolveAsync(PendingInteraction interaction, InteractionAnswer answer, CancellationToken cancellationToken)
    {
        var decision = answer.Decision switch
        {
            InteractionDecisions.Approve => HookDecisions.Allow,
            InteractionDecisions.Deny => HookDecisions.Deny,
            _ => null,
        };
        if (decision is null)
            return DispatchStatus.Rejected;

        if (await ResolveThroughChannelAsync(interaction, decision, cancellationToken) is { } status)
            return status;

        return _pending.TryRemove(interaction.Id, out var waiting) && waiting.TrySetResult(decision)
            ? DispatchStatus.Accepted
            : DispatchStatus.Unavailable;
    }

    /// <summary>Trata um evento de hook; <paramref name="cancellationToken"/> cancela quando o cliente desiste.</summary>
    public async Task<HookResponse> HandleAsync(HookRequest request, CancellationToken cancellationToken)
    {
        if (await HandleAttachedAsync(request, cancellationToken) is { } attached)
            return attached;

        if (!await presence.IsAwayAsync(cancellationToken))
            return HookResponse.None;

        switch (request.Event)
        {
            case HookEvents.PermissionRequest:
                return await AskAsync(request, cancellationToken);
            case HookEvents.Stop:
                await NotifyAsync(request, "Sessão do terminal concluiu o turno", request.Text("last_assistant_message") ?? "(sem texto)", cancellationToken);
                break;
            case HookEvents.Notification when request.Text("notification_type") == "idle_prompt":
                await NotifyAsync(request, "Sessão do terminal aguardando você", request.Text("message") ?? "Claude está aguardando.", cancellationToken);
                break;
            default:
                break;
        }

        return HookResponse.None;
    }

    private async Task<HookResponse> AskAsync(HookRequest request, CancellationToken cancellationToken)
    {
        var sessionId = request.Text("session_id") ?? "terminal";
        var folder = request.Text("cwd");
        var tool = request.Text("tool_name") ?? "ferramenta";
        var input = request.Payload["tool_input"];
        var summary = Summary(tool, input);
        var interaction = new PendingInteraction(
            InteractionKind.ToolConfirmation,
            Guid.NewGuid().ToString("N"),
            null,
            $"Claude Code no terminal quer usar {tool}",
            $"Pasta: {folder ?? "?"}\n\n{JsonText.Pretty(input)}",
            [],
            RequiresExternalUrl: false)
        {
            Origin = new InteractionOrigin(name, SourceTypes.ClaudeCode, "terminal", sessionId, folder),
        };

        var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[interaction.Id] = waiting;
        try
        {
            await bus.PublishAsync(new PermissionRequest(sessionId, Now, interaction), cancellationToken);
            var decision = await waiting.Task.WaitAsync(requestTimeToLive, timeProvider, cancellationToken);
            var approved = decision == HookDecisions.Allow;
            await PublishAsync(new TerminalNotice(sessionId, Now, "Pocket Relay", $"{(approved ? "✅ Aprovado" : "⛔ Recusado")} (terminal): {summary}"));
            return approved
                ? new HookResponse(HookDecisions.Allow)
                : new HookResponse(HookDecisions.Deny, "Recusado pelo usuário no Pocket Relay.");
        }
        catch (TimeoutException)
        {
            LogExpired();
            await PublishAsync(new TerminalNotice(sessionId, Now, "Pocket Relay", $"⏱️ Sem resposta no prazo; o pedido continua no terminal: {summary}"));
            return HookResponse.None;
        }
        catch (OperationCanceledException)
        {
            // O cliente desistiu (pedido respondido no terminal ou sessão encerrada).
            return HookResponse.None;
        }
        finally
        {
            _ = _pending.TryRemove(interaction.Id, out _);
        }
    }

    private Task NotifyAsync(HookRequest request, string title, string text, CancellationToken cancellationToken)
    {
        var folder = request.Text("cwd");
        var body = folder is null ? text : $"{text}\n\nPasta: {folder}";
        return bus.PublishAsync(new TerminalNotice(request.Text("session_id") ?? "terminal", Now, title, body), cancellationToken).AsTask();
    }

    private async Task PublishAsync(ConversationEvent conversationEvent)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await bus.PublishAsync(conversationEvent, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            LogPublishDropped(conversationEvent.GetType().Name);
        }
    }

    /// <summary>Resumo do pedido para o aviso de decisão (ex.: <c>Write /pasta/arquivo.txt</c>).</summary>
    internal static string Summary(string tool, JsonNode? input)
    {
        var target = input?["file_path"] ?? input?["command"] ?? input?["path"] ?? input?["url"];
        return target is JsonValue value && value.TryGetValue<string>(out var text) ? $"{tool} {text}" : tool;
    }

    private DateTimeOffset Now => timeProvider.GetUtcNow();

    [LoggerMessage(EventId = 3201, Level = LogLevel.Information, Message = "Pedido de permissão do terminal sem resposta no prazo; devolvido ao terminal.")]
    private partial void LogExpired();

    [LoggerMessage(EventId = 3202, Level = LogLevel.Warning, Message = "Aviso {EventType} do terminal descartado: barramento indisponível.")]
    private partial void LogPublishDropped(string eventType);
}
