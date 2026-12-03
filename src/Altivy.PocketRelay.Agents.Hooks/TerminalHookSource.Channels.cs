using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Agents.Hooks;

/// <summary>
/// Conversa pelo canal com sessões abertas no terminal (S3-10), pelos channels do Claude Code: a sessão
/// aberta com <c>--dangerously-load-development-channels server:pocket-relay</c> conecta o
/// <c>pocket-relay-hook channel</c> ao socket dos hooks e aparece em <c>/chats</c>; <c>/conectar</c> liga a
/// conversa do canal a ela, sem <c>/exit</c> nem um segundo processo. Com channels bloqueado (organização,
/// flag ausente), as sessões seguem no fluxo atual: modo ausente e <c>/exit</c> + <c>/retomar</c>.
/// </summary>
internal sealed partial class TerminalHookSource : IAttachableAgent
{
    /// <summary>Flag que abre a sessão com o channel do Pocket Relay.</summary>
    internal const string ChannelFlag = "--dangerously-load-development-channels server:pocket-relay";

    private readonly ConcurrentDictionary<string, TerminalChannel> _channels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (TerminalChannel Channel, string RequestId)> _channelPending = new(StringComparer.Ordinal);

    /// <summary>Sessões do terminal com o channel conectado agora.</summary>
    internal IReadOnlyCollection<TerminalChannel> OpenChannels => [.. _channels.Values];

    public async Task<IReadOnlyList<AgentConversation>> ListConversationsAsync(CancellationToken cancellationToken)
    {
        if (!(await _channelSupport.GetAsync(cancellationToken)).Available)
            return [];

        return [.. _channels.Values
            .OrderByDescending(channel => channel.OpenedAt)
            .Select(channel => new AgentConversation(channel.AgentSessionId, $"sessão do terminal em {FolderName(channel.Folder)}", channel.Folder))];
    }

    public async Task<string?> StartAsync(StartSessionRequest request, CancellationToken cancellationToken)
    {
        if (await _channelSupport.GetAsync(cancellationToken) is { Available: false } support)
            throw new AgentUnavailableException(Fallback(support.Reason));

        if (request.Resume is not { } agentSessionId)
            throw new AgentUnavailableException($"O agente {name} conduz sessões que já estão abertas no terminal: use /chats {name} e /conectar <id>.");

        if (!_channels.TryGetValue(agentSessionId, out var channel))
            throw new AgentUnavailableException(NotOpen(agentSessionId));

        channel.Attach(request.SessionId, request.MirrorAll);
        LogAttached(channel.ShortId);
        return agentSessionId;
    }

    public async Task SendAsync(AgentSession session, UserMessage message, CancellationToken cancellationToken)
    {
        if (session.AgentSessionId is not { } agentSessionId || !_channels.TryGetValue(agentSessionId, out var channel))
            throw new AgentUnavailableException(NotOpen(session.AgentSessionId ?? session.ShortId));

        // Depois de um reinício do Relay, o vínculo volta na primeira mensagem.
        if (channel.RelaySessionId != session.Id)
            channel.Attach(session.Id, session.MirrorAll);

        channel.StartChannelTurn();
        var line = new JsonObject
        {
            ["type"] = "message",
            ["content"] = message.Text,
            ["meta"] = new JsonObject { ["chat_id"] = session.ShortId, ["sender"] = message.Sender.Channel },
        };
        try
        {
            await channel.SendAsync(line, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            throw new AgentUnavailableException(NotOpen(agentSessionId), exception);
        }
    }

    public Task InterruptAsync(AgentSession session, CancellationToken cancellationToken) =>
        throw new AgentUnavailableException("O channel não interrompe o turno: use Esc no terminal.");

    public Task StopAsync(AgentSession session, CancellationToken cancellationToken)
    {
        if (session.AgentSessionId is { } agentSessionId && _channels.TryGetValue(agentSessionId, out var channel))
            _ = channel.Detach(session.Id);

        return Task.CompletedTask;
    }

    public string TerminalCommand(AgentSession session) =>
        $"A sessão continua aberta no terminal (pasta {session.Folder}); o canal deixou de conduzi-la. "
        + $"Para conversar daqui de novo: /conectar {Short(session.AgentSessionId)} {name}";

    public void SetMirror(AgentSession session, bool mirrorAll)
    {
        if (session.AgentSessionId is { } agentSessionId && _channels.TryGetValue(agentSessionId, out var channel))
            channel.MirrorAll = mirrorAll;
    }

    public async ValueTask<string?> DescribeAsync(CancellationToken cancellationToken)
    {
        var support = await _channelSupport.GetAsync(cancellationToken);
        if (!support.Available)
            return $"Sessões do terminal: fluxo atual, sem channels ({support.Reason}). Aprovações com /ausente; para conversar daqui, /exit no terminal e /retomar.";

        var open = _channels.Values.ToList();
        return $"Sessões do terminal: channels ({support.Reason}); {open.Count} aberta(s) com o canal, "
            + $"{open.Count(channel => channel.RelaySessionId is not null)} conectada(s). Veja /chats {name}.";
    }

    public async ValueTask<string?> EmptyListHintAsync(CancellationToken cancellationToken)
    {
        var support = await _channelSupport.GetAsync(cancellationToken);
        return support.Available
            ? $"Nenhuma sessão do terminal aberta com o canal. Abra com: claude {ChannelFlag} (ou cl -d <pasta> -- {ChannelFlag})."
            : Fallback(support.Reason);
    }

    /// <summary>
    /// Atende a conexão do <c>pocket-relay-hook channel</c> até ela fechar: registra a sessão, avisa o canal
    /// e repassa respostas e pedidos de permissão à sessão do Relay conectada.
    /// </summary>
    internal async Task ServeChannelAsync(
        HookRequest open,
        Func<CancellationToken, Task<string?>> readLine,
        Func<JsonObject, CancellationToken, Task> write,
        CancellationToken cancellationToken)
    {
        if (open.Text("session_id") is not { Length: > 0 } agentSessionId)
            return;

        var channel = new TerminalChannel(agentSessionId, open.Text("cwd") ?? "?", Now, write);
        _channels[agentSessionId] = channel;
        LogChannelOpened(channel.ShortId);
        await AnnounceAsync(channel, cancellationToken);
        try
        {
            while (await readLine(cancellationToken) is { } line)
                await HandleChannelLineAsync(channel, line, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Sessão encerrada ou Relay parando.
        }
        finally
        {
            _ = _channels.TryRemove(KeyValuePair.Create(agentSessionId, channel));
            DropPending(channel);
            LogChannelClosed(channel.ShortId);
            if (channel.RelaySessionId is { } relaySessionId)
            {
                await PublishAsync(new SessionStateChanged(relaySessionId, Now, SessionStatus.Stopped, SessionOwner.Terminal));
                await PublishAsync(new AgentError(
                    relaySessionId,
                    Now,
                    $"A sessão do terminal {channel.ShortId} fechou: as mensagens daqui não chegam mais. "
                    + $"Abra de novo no terminal com {ChannelFlag} e use /chats {name}."));
            }
        }
    }

    /// <summary>Evento de hook de uma sessão conectada pelo channel: o fim do turno volta ao canal.</summary>
    private async Task<HookResponse?> HandleAttachedAsync(HookRequest request, CancellationToken cancellationToken)
    {
        if (request.Text("session_id") is not { } agentSessionId
            || !_channels.TryGetValue(agentSessionId, out var channel)
            || channel.RelaySessionId is not { } relaySessionId)
            return null;

        // A permissão chega pelo channel (claude/channel/permission); o hook não abre um segundo cartão.
        if (request.Event != HookEvents.Stop)
            return HookResponse.None;

        DropPending(channel);
        var (channelTurn, replied) = channel.CompleteTurn();
        var last = request.Text("last_assistant_message") ?? "(sem texto)";
        if (channelTurn)
            await bus.PublishAsync(new TurnCompleted(relaySessionId, Now, null, null, replied ? null : last), cancellationToken);
        else if (channel.MirrorAll)
            await bus.PublishAsync(new TurnCompleted(relaySessionId, Now, null, null, $"(turno do terminal) {last}"), cancellationToken);

        return HookResponse.None;
    }

    private async Task HandleChannelLineAsync(TerminalChannel channel, string line, CancellationToken cancellationToken)
    {
        JsonObject? json;
        try
        {
            json = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            json = null;
        }

        if (json is null || channel.RelaySessionId is not { } relaySessionId)
            return;

        switch (Text(json, "type"))
        {
            case "reply" when Text(json, "text") is { Length: > 0 } text:
                channel.MarkReplied();
                await bus.PublishAsync(new AgentText(relaySessionId, Now, text, Final: false), cancellationToken);
                break;
            case "permission_request" when Text(json, "request_id") is { Length: > 0 } requestId:
                await AskThroughChannelAsync(channel, relaySessionId, requestId, json, cancellationToken);
                break;
            default:
                break;
        }
    }

    private async Task AskThroughChannelAsync(TerminalChannel channel, string relaySessionId, string requestId, JsonObject request, CancellationToken cancellationToken)
    {
        var tool = Text(request, "tool_name") is { Length: > 0 } named ? named : "ferramenta";
        var description = Text(request, "description") ?? string.Empty;
        var preview = Text(request, "input_preview") ?? string.Empty;
        var interaction = new PendingInteraction(
            InteractionKind.ToolConfirmation,
            Guid.NewGuid().ToString("N"),
            null,
            $"Claude Code no terminal quer usar {tool}",
            $"Pasta: {channel.Folder}\n\n{description}\n\n{preview}".TrimEnd(),
            [],
            RequiresExternalUrl: false)
        {
            Origin = new InteractionOrigin(name, SourceTypes.ClaudeCode, "terminal", channel.AgentSessionId, channel.Folder),
        };

        _channelPending[interaction.Id] = (channel, requestId);
        await bus.PublishAsync(new PermissionRequest(relaySessionId, Now, interaction), cancellationToken);
    }

    private bool IsChannelPending(PendingInteraction interaction) => _channelPending.ContainsKey(interaction.Id);

    /// <summary>Veredito do canal ao Claude Code; vale a primeira resposta (terminal ou canal).</summary>
    private async Task<DispatchStatus?> ResolveThroughChannelAsync(PendingInteraction interaction, string decision, CancellationToken cancellationToken)
    {
        if (!_channelPending.TryRemove(interaction.Id, out var pending))
            return null;

        var behavior = decision == HookDecisions.Allow ? "allow" : "deny";
        try
        {
            await pending.Channel.SendAsync(new JsonObject { ["type"] = "permission", ["request_id"] = pending.RequestId, ["behavior"] = behavior }, cancellationToken);
            return DispatchStatus.Accepted;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return DispatchStatus.Unavailable;
        }
    }

    private void DropPending(TerminalChannel channel)
    {
        foreach (var (id, pending) in _channelPending)
        {
            if (ReferenceEquals(pending.Channel, channel))
                _ = _channelPending.TryRemove(id, out _);
        }
    }

    private async Task AnnounceAsync(TerminalChannel channel, CancellationToken cancellationToken)
    {
        var support = await _channelSupport.GetAsync(cancellationToken);
        var text = support.Available
            ? $"Sessão {channel.ShortId} aberta no terminal com o canal, em {channel.Folder}. Para conversar daqui: /conectar {channel.ShortId} {name}"
            : $"Sessão {channel.ShortId} aberta no terminal com o canal, em {channel.Folder}, mas {Fallback(support.Reason)}";
        await PublishAsync(new TerminalNotice(channel.AgentSessionId, Now, "Sessão do terminal com o canal", text));
    }

    private static string Fallback(string reason) =>
        $"channels indisponível ({reason}): as sessões do terminal seguem no fluxo atual. "
        + "Aprovações pelo canal com /ausente; para conversar daqui, /exit no terminal e /retomar.";

    private string NotOpen(string agentSessionId) =>
        $"A sessão do terminal {Short(agentSessionId)} não está aberta com o canal (fechada, ou aberta sem {ChannelFlag}). Veja /chats {name}.";

    private static string Short(string? id) => id is { Length: > 8 } ? id[..8] : id ?? "?";

    private static string FolderName(string folder) =>
        Path.GetFileName(folder.TrimEnd('/')) is { Length: > 0 } last ? last : folder;

    private static string? Text(JsonObject json, string property) =>
        json[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    [LoggerMessage(EventId = 3203, Level = LogLevel.Information, Message = "Channel da sessão do terminal {SessionId} conectado.")]
    private partial void LogChannelOpened(string sessionId);

    [LoggerMessage(EventId = 3204, Level = LogLevel.Information, Message = "Channel da sessão do terminal {SessionId} fechado.")]
    private partial void LogChannelClosed(string sessionId);

    [LoggerMessage(EventId = 3205, Level = LogLevel.Information, Message = "Sessão do terminal {SessionId} conectada a uma conversa do canal.")]
    private partial void LogAttached(string sessionId);
}
