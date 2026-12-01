using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Application.Channels;

/// <summary>O que um conector de canal sabe fazer.</summary>
[Flags]
internal enum ChannelCapabilities
{
    None = 0,

    /// <summary>Publica pedidos com botoes/campos e devolve a resposta (<see cref="IChannelConnector.AskAsync"/>).</summary>
    Decisions = 1,

    /// <summary>Publica avisos e saidas do agente sem resposta (<see cref="IChannelConnector.SendAsync"/>).</summary>
    Notifications = 2,

    /// <summary>Recebe mensagens livres do usuario.</summary>
    FreeText = 4,
}

/// <summary>Resposta bruta recebida no canal; o nucleo valida token, identidade e decisao.</summary>
/// <param name="Responder">Quem respondeu, segundo a identidade autenticada do canal (nunca o texto do cartao).</param>
/// <param name="CorrelationToken">Token de correlacao devolvido pelo botao.</param>
/// <param name="Decision">Decisao do botao (ver <see cref="InteractionDecisions"/>).</param>
/// <param name="Data">Campos preenchidos (respostas das perguntas), como objeto JSON.</param>
internal sealed record ChannelReply(ChannelIdentity Responder, string? CorrelationToken, string? Decision, JsonElement Data);

/// <summary>Resultado de <see cref="IChannelConnector.AskAsync"/>: a resposta, ou o motivo de nao haver.</summary>
internal sealed record ChannelAskResult(ChannelReply? Reply, InteractionOutcome Failure)
{
    public static ChannelAskResult Answered(ChannelReply reply) => new(reply, InteractionOutcome.Accepted);

    public static ChannelAskResult Failed(InteractionOutcome outcome) => new(null, outcome);
}

internal enum ChannelDelivery
{
    Delivered = 1,
    DryRun = 2,
    Unsupported = 3,
    Unavailable = 4,
}

/// <summary>Conector de canal (Teams, Slack, Telegram, WhatsApp).</summary>
internal interface IChannelConnector
{
    string Name { get; }

    /// <summary>Tipo do conector (ex.: <c>teams-workflow</c>).</summary>
    string Type { get; }

    ChannelCapabilities Capabilities { get; }

    /// <summary>
    /// Publica o pedido com a referencia opaca e aguarda a resposta ate o prazo da correlacao,
    /// parando quando <paramref name="isStillPending"/> indicar que o pedido foi resolvido na fonte.
    /// </summary>
    /// <param name="interaction">Pedido pendente.</param>
    /// <param name="correlation">Referencia emitida para este pedido.</param>
    /// <param name="isStillPending">Consulta o estado do pedido na fonte.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    /// <returns>A resposta bruta, ou <c>DryRun</c>, <c>Unsupported</c>, <c>DeliveryUnavailable</c>, <c>Expired</c>, <c>RuntimeRequestGone</c>.</returns>
    Task<ChannelAskResult> AskAsync(
        PendingInteraction interaction,
        IssuedCorrelation correlation,
        Func<bool> isStillPending,
        CancellationToken cancellationToken);

    /// <summary>Publica um evento informativo da conversa (saida do agente, fim de turno, estado, erro, aviso do Relay).</summary>
    /// <param name="conversationEvent">Evento a publicar.</param>
    /// <param name="conversationId">Conversa de destino no canal; canais com destino unico (Teams Workflow) a ignoram.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    /// <returns>Resultado da entrega.</returns>
    Task<ChannelDelivery> SendAsync(ConversationEvent conversationEvent, string conversationId, CancellationToken cancellationToken);
}

/// <summary>Localiza conectores de canal.</summary>
internal interface IChannelCatalog
{
    /// <summary>Canal usado quando a conversa ainda nao tem vinculo (o primeiro registrado).</summary>
    IChannelConnector? Default { get; }

    bool TryGet(string name, [NotNullWhen(true)] out IChannelConnector? channel);
}

internal sealed class ChannelCatalog(IEnumerable<IChannelConnector> channels) : IChannelCatalog
{
    private readonly List<IChannelConnector> _channels = [.. channels];

    public IChannelConnector? Default => _channels.Count > 0 ? _channels[0] : null;

    public bool TryGet(string name, [NotNullWhen(true)] out IChannelConnector? channel)
    {
        channel = _channels.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal));
        return channel is not null;
    }
}

/// <summary>Conversas conhecidas de todo canal.</summary>
internal static class ChannelConversations
{
    /// <summary>Conversa principal do canal (no Teams, o chat do Workflow).</summary>
    public const string Primary = "default";
}
