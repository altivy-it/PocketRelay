using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Application.Routing;

internal sealed partial class ConversationRouter
{
    /// <summary>
    /// Trata um evento publicado por um agente: permissoes e perguntas vao para o fluxo de aprovacao;
    /// estado e fim de turno atualizam a sessao; os informativos vao para as conversas vinculadas.
    /// </summary>
    internal async Task HandleEventAsync(ConversationEvent conversationEvent, CancellationToken cancellationToken)
    {
        switch (conversationEvent)
        {
            case PermissionRequest permission:
                await interactions.EnqueueAsync(permission.Interaction, cancellationToken);
                return;
            case Question question:
                await interactions.EnqueueAsync(question.Interaction, cancellationToken);
                return;
            case UserMessage:
                return;
            case SessionStateChanged state:
                _ = await UpdateSessionAsync(state.SessionId, session => session with { Status = state.Status, Owner = state.Owner }, cancellationToken);
                break;
            case TurnCompleted turn:
                var turnSession = await UpdateSessionAsync(
                    turn.SessionId,
                    session => session.Status == SessionStatus.Busy ? session with { Status = SessionStatus.Idle } : session,
                    cancellationToken);
                metrics?.Turn(turnSession?.Agent ?? "unknown");
                break;
            case AgentError error when metrics is not null:
                metrics.AgentError((await store.GetAsync(error.SessionId, cancellationToken))?.Agent ?? "unknown");
                break;
            default:
                break;
        }

        await DeliverAsync(conversationEvent, cancellationToken);
    }

    private async Task PumpEventsAsync(CancellationToken cancellationToken)
    {
        await foreach (var conversationEvent in bus.Reader.ReadAllAsync(cancellationToken))
        {
            try
            {
                await HandleEventAsync(conversationEvent, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogEventFailed(exception.GetType().Name);
            }
        }
    }

    private async Task DeliverAsync(ConversationEvent conversationEvent, CancellationToken cancellationToken)
    {
        // Sessões abertas no terminal não têm vínculo: o aviso vai para a conversa principal.
        if (conversationEvent is TerminalNotice && channels.Default is { } primary)
        {
            var sent = await primary.SendAsync(conversationEvent, ChannelConversations.Primary, cancellationToken);
            CountDelivery(primary.Name, sent);
            if (sent is ChannelDelivery.Unavailable)
                LogDeliveryFailed(primary.Name, sent);

            return;
        }

        foreach (var binding in await store.GetBindingsAsync(conversationEvent.SessionId, cancellationToken))
        {
            if (!channels.TryGet(binding.Channel, out var channel))
                continue;

            var delivery = await channel.SendAsync(conversationEvent, binding.ConversationId, cancellationToken);
            CountDelivery(binding.Channel, delivery);
            if (delivery is ChannelDelivery.Unavailable)
                LogDeliveryFailed(binding.Channel, delivery);
        }
    }

    /// <summary>Aplica a mudança à sessão e devolve a sessão (antes da mudança), ou <see langword="null"/> se não existir.</summary>
    private async Task<AgentSession?> UpdateSessionAsync(string sessionId, Func<AgentSession, AgentSession> change, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(sessionId, cancellationToken) is not { } session)
            return null;

        var updated = change(session);
        if (updated != session)
            await store.SaveAsync(updated with { UpdatedAt = Now }, cancellationToken);

        return session;
    }
}
