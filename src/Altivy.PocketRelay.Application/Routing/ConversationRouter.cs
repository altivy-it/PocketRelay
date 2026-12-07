using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Application.Sessions;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Application.Routing;

/// <summary>
/// Liga canais e agentes: interpreta mensagens e comandos recebidos dos canais (de remetentes
/// autorizados) e entrega os eventos dos agentes as conversas vinculadas a cada sessao.
/// Pedidos de permissao e perguntas seguem pelo fluxo de aprovacao com HMAC.
/// </summary>
internal sealed partial class ConversationRouter(
    IChannelInputQueue inputs,
    IConversationBus bus,
    IInteractionQueue interactions,
    ISessionStore store,
    IAgentCatalog agents,
    IChannelCatalog channels,
    IdentityRegistry identity,
    PairingService pairing,
    IPresenceState presence,
    TimeProvider timeProvider,
    IOptions<RelayOptions> options,
    ILogger<ConversationRouter> logger,
    RelayMetrics? metrics = null) : BackgroundService
{
    private readonly SessionOptions _sessions = options.Value.Sessions;
    private readonly ILogger<ConversationRouter> _logger = logger;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(PumpInputsAsync(stoppingToken), PumpEventsAsync(stoppingToken));

    /// <summary>Processa uma entrada do canal; remetente nao autorizado e ignorado sem resposta.</summary>
    internal async Task HandleInputAsync(ChannelInput input, CancellationToken cancellationToken)
    {
        var command = CommandParser.Parse(input.Text);
        if (!identity.IsAuthorized(input.Sender))
        {
            // Quem não está autorizado só pode parear; tentativa errada não recebe resposta.
            if (command is { Kind: CommandKind.Pair, Arguments.Count: 1 })
                await PairAsync(input, command.Arguments[0], cancellationToken);
            else
                LogUnauthorized(input.Channel, IdentityRegistry.ShortId(input.Sender));

            CountMessage(input, "unauthorized");
            return;
        }

        CountMessage(input, command is null ? "forwarded" : "command");
        if (command is not null)
            await ExecuteAsync(command, input, cancellationToken);
        else if (SessionTargets.Split(input.Text) is var (target, text))
            await ForwardToAsync(input, target, text, cancellationToken);
        else
            await ForwardAsync(input, CommandParser.MessageText(input.Text), cancellationToken);
    }

    private async Task PumpInputsAsync(CancellationToken cancellationToken)
    {
        await foreach (var input in inputs.Reader.ReadAllAsync(cancellationToken))
        {
            try
            {
                await HandleInputAsync(input, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogInputFailed(exception.GetType().Name);
                CountMessage(input, "failed");
                await ReplyAsync(input, "Falha ao processar a mensagem; veja o log do Relay.", string.Empty, cancellationToken);
            }
        }
    }

    private async Task ForwardAsync(ChannelInput input, string text, CancellationToken cancellationToken)
    {
        if (await ActiveSessionAsync(input, cancellationToken) is { } session)
            await SendToAsync(input, session, text, cancellationToken);
        else
            await ReplyAsync(input, "Nenhuma sessão ativa nesta conversa. Use /nova <pasta> ou /usar <id>.", string.Empty, cancellationToken);
    }

    /// <summary><c>@alvo texto</c>: envia à sessão do repositório (ou id) sem mudar a sessão ativa.</summary>
    private async Task ForwardToAsync(ChannelInput input, string target, string text, CancellationToken cancellationToken)
    {
        if (await FindTargetAsync(input, target, cancellationToken) is not { } session)
            return;

        if (text.Length == 0)
        {
            await ReplyAsync(input, $"Uso: @{target} <mensagem> (envia à sessão {session.Label} sem mudar a ativa).", session.Id, cancellationToken);
            return;
        }

        // A resposta volta para esta conversa, mesmo que a sessão tenha sido criada em outra.
        await store.FollowAsync(new ConversationBinding(input.Channel, input.ConversationId, session.Id, Now), cancellationToken);
        await SendToAsync(input, session, text, cancellationToken);
    }

    /// <summary>Sessão pelo id (ou prefixo) ou pelo repositório; responde o motivo quando não há uma só.</summary>
    private async Task<AgentSession?> FindTargetAsync(ChannelInput input, string target, CancellationToken cancellationToken)
    {
        if (await store.FindAsync(target, cancellationToken) is { } byId)
            return byId;

        var matches = SessionTargets.Match(await store.ListAsync(cancellationToken), target);
        if (matches.Count == 1)
            return matches[0];

        var reason = matches.Count == 0
            ? $"Sessão '{target}' não encontrada: use o nome do repositório ou o id de /sessoes."
            : $"Há {matches.Count} sessões em execução de '{target}' ({string.Join(", ", matches.Select(session => session.ShortId))}): use o id.";
        await ReplyAsync(input, reason, string.Empty, cancellationToken);
        return null;
    }

    private async Task SendToAsync(ChannelInput input, AgentSession session, string text, CancellationToken cancellationToken)
    {
        if (await RunningAgentAsync(input, session, cancellationToken) is not { } agent)
            return;

        try
        {
            await agent.SendAsync(session, new UserMessage(session.Id, Now, text, input.Sender), cancellationToken);
        }
        catch (AgentUnavailableException exception)
        {
            await ReplyAsync(input, exception.Message, session.Id, cancellationToken);
            return;
        }

        await store.SaveAsync(session with { Status = SessionStatus.Busy, UpdatedAt = Now }, cancellationToken);
    }

    /// <summary>Agente da sessao quando ela esta com o Relay e em execucao; caso contrario, responde o motivo.</summary>
    private async Task<IConversationalAgent?> RunningAgentAsync(ChannelInput input, AgentSession session, CancellationToken cancellationToken)
    {
        var reason = session switch
        {
            { Owner: SessionOwner.Terminal } => $"A sessão {session.ShortId} está com o terminal. Use /retomar {session.ShortId}.",
            { Status: SessionStatus.Stopped or SessionStatus.Failed } => $"A sessão {session.ShortId} está encerrada. Use /retomar {session.ShortId}.",
            _ => null,
        };
        if (reason is null && agents.TryGet<IConversationalAgent>(session.Agent, out var agent))
            return agent;

        await ReplyAsync(input, reason ?? $"O agente '{session.Agent}' da sessão {session.ShortId} não está disponível.", session.Id, cancellationToken);
        return null;
    }

    private async Task<AgentSession?> ActiveSessionAsync(ChannelInput input, CancellationToken cancellationToken) =>
        await store.GetBindingAsync(input.Channel, input.ConversationId, cancellationToken) is { } binding
            ? await store.GetAsync(binding.SessionId, cancellationToken)
            : null;

    private Task BindAsync(ChannelInput input, AgentSession session, CancellationToken cancellationToken) =>
        store.BindAsync(new ConversationBinding(input.Channel, input.ConversationId, session.Id, Now), cancellationToken);

    private async Task ReplyAsync(ChannelInput input, string text, string sessionId, CancellationToken cancellationToken)
    {
        if (!channels.TryGet(input.Channel, out var channel))
            return;

        var delivery = await channel.SendAsync(new RelayNotice(sessionId, Now, text), input.ConversationId, cancellationToken);
        CountDelivery(input.Channel, delivery);
        if (delivery is ChannelDelivery.Unavailable or ChannelDelivery.Unsupported)
            LogDeliveryFailed(input.Channel, delivery);
    }

    private DateTimeOffset Now => timeProvider.GetUtcNow();

    private void CountMessage(ChannelInput input, string result) =>
        metrics?.Message(input.Channel, result);

    private void CountDelivery(string channel, ChannelDelivery delivery) =>
        metrics?.Delivery(channel, delivery.ToString().ToLowerInvariant());
}
