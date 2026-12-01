using System.Text.Json;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Channels.Teams;

/// <summary>
/// Canal <c>teams-workflow</c>: publica Adaptive Cards por um Teams Workflow (webhook de saida),
/// acompanha a resposta assincrona (<c>202</c> + <c>Location</c>) e devolve a resposta bruta
/// <c>{responder, data}</c> ao nucleo. Sem bot, Graph ou ingress.
/// </summary>
internal sealed partial class TeamsChannelConnector(
    IAdaptiveCardBuilder cardBuilder,
    WorkflowPoller poller,
    IOptions<RelayOptions> options,
    ILogger<TeamsChannelConnector> logger) : IChannelConnector
{
    public const string ChannelType = "teams-workflow";

    /// <summary>Nome padrao do canal, usado quando <c>Relay:Channels</c> nao e configurado.</summary>
    public const string DefaultName = ChannelOptions.DefaultTeamsName;

    /// <summary>O Workflow publica sempre no mesmo chat: a conversa do Teams e unica.</summary>
    public const string ConversationId = ChannelConversations.Primary;

    private readonly RelayOptions _options = options.Value;
    private readonly ILogger<TeamsChannelConnector> _logger = logger;

    public string Name { get; } = ResolveName(options.Value);

    public string Type => ChannelType;

    public ChannelCapabilities Capabilities =>
        ChannelCapabilities.Decisions
        | (_options.Workflow.InfoBranch ? ChannelCapabilities.Notifications : ChannelCapabilities.None)
        | (_options.Workflow.Composer ? ChannelCapabilities.FreeText : ChannelCapabilities.None);

    public async Task<ChannelAskResult> AskAsync(
        PendingInteraction interaction,
        IssuedCorrelation correlation,
        Func<bool> isStillPending,
        CancellationToken cancellationToken)
    {
        var card = cardBuilder.Build(interaction, correlation);
        if (card.Oversized)
            LogOversized(_options.Cards.MaxCardBytes);

        if (card.Payload is null)
            return ChannelAskResult.Failed(InteractionOutcome.Unsupported);

        if (_options.DryRun)
            return ChannelAskResult.Failed(InteractionOutcome.DryRun);

        foreach (var continuation in card.Continuations)
        {
            if (!IsAccepted(await poller.TryPostAsync(continuation, cancellationToken)))
                return ChannelAskResult.Failed(InteractionOutcome.DeliveryUnavailable);
        }

        var delivery = await poller.TryPostAsync(card.Payload, cancellationToken);
        if (delivery?.Status != WebhookDeliveryStatus.AwaitingResponse || delivery.StatusLocation is null)
        {
            LogDelivery(delivery?.Status, delivery?.HttpStatus ?? 0);
            return ChannelAskResult.Failed(InteractionOutcome.DeliveryUnavailable);
        }

        var wait = await poller.WaitAsync(delivery.StatusLocation, correlation.ExpiresAt, isStillPending, cancellationToken);
        return wait.Status switch
        {
            WorkflowWaitStatus.Completed when TryParseReply(wait.Body!, Name, out var reply) => ChannelAskResult.Answered(reply),
            WorkflowWaitStatus.Completed => Malformed(),
            WorkflowWaitStatus.NoLongerPending => ChannelAskResult.Failed(InteractionOutcome.RuntimeRequestGone),
            WorkflowWaitStatus.Expired => ChannelAskResult.Failed(InteractionOutcome.Expired),
            _ => ChannelAskResult.Failed(InteractionOutcome.DeliveryUnavailable),
        };
    }

    // O Workflow publica sempre no mesmo chat; conversationId nao muda o destino.
    public async Task<ChannelDelivery> SendAsync(ConversationEvent conversationEvent, string conversationId, CancellationToken cancellationToken)
    {
        var parts = cardBuilder.BuildNotice(conversationEvent);
        if (parts.Count == 0)
            return ChannelDelivery.Unsupported;

        if (!_options.Workflow.InfoBranch)
        {
            LogInfoBranchDisabled();
            return ChannelDelivery.Unsupported;
        }

        if (_options.DryRun)
            return ChannelDelivery.DryRun;

        foreach (var part in parts)
        {
            if (!IsAccepted(await poller.TryPostAsync(part, cancellationToken)))
                return ChannelDelivery.Unavailable;
        }

        return ChannelDelivery.Delivered;
    }

    /// <summary>Nome configurado do canal <c>teams-workflow</c> (padrao <c>teams</c>).</summary>
    public static string ResolveName(RelayOptions options) => options.TeamsChannel()?.Name ?? DefaultName;

    /// <summary>Le o corpo da acao Response do Workflow: <c>{responder: {objectId, tenantId}, data: {...}}</c>.</summary>
    internal static bool TryParseReply(string body, string channel, out ChannelReply reply)
    {
        reply = default!;
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return false;
        }

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("responder", out var responder)
            || responder.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object)
            return false;

        reply = new ChannelReply(
            new ChannelIdentity(channel, JsonReader.GetString(responder, "objectId") ?? string.Empty, JsonReader.GetString(responder, "tenantId")),
            JsonReader.GetString(data, CardDataKeys.CorrelationToken),
            JsonReader.GetString(data, CardDataKeys.Decision),
            data);
        return true;
    }

    private ChannelAskResult Malformed()
    {
        LogMalformedReply();
        return ChannelAskResult.Failed(InteractionOutcome.Invalid);
    }

    private bool IsAccepted(WebhookDelivery? delivery)
    {
        if (delivery?.Status is WebhookDeliveryStatus.AcceptedWithoutReturn or WebhookDeliveryStatus.AwaitingResponse)
            return true;

        LogDelivery(delivery?.Status, delivery?.HttpStatus ?? 0);
        return false;
    }
}
