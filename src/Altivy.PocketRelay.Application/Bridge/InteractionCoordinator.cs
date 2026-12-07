using System.Security.Cryptography;
using System.Text;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Application.Interactions;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Domain.Interactions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Application.Bridge;

/// <summary>
/// Conduz um pedido pendente pelo ciclo completo, independente de canal e de agente: emite a
/// referencia opaca, pede a resposta ao canal, valida e entrega ao mesmo pedido na fonte.
/// </summary>
internal sealed partial class InteractionCoordinator(
    ICorrelationTokenService tokens,
    IReplyValidator validator,
    IAgentCatalog agents,
    IChannelCatalog channels,
    IOptions<RelayOptions> options,
    ILogger<InteractionCoordinator> logger,
    RelayMetrics? metrics = null) : IInteractionBridge
{
    private readonly RelayOptions _options = options.Value;
    private readonly ILogger<InteractionCoordinator> _logger = logger;

    public async Task<InteractionOutcome> ProcessAsync(PendingInteraction interaction, CancellationToken cancellationToken)
    {
        var outcome = await RunAsync(interaction, cancellationToken);
        metrics?.Request(interaction.Kind.ToString().ToLowerInvariant(), interaction.Origin.Source, outcome.ToString().ToLowerInvariant());
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var fingerprint = Fingerprint(interaction.Key);
            LogOutcome(interaction.Kind, fingerprint, interaction.Origin.Source, outcome);
        }

        return outcome;
    }

    private async Task<InteractionOutcome> RunAsync(PendingInteraction interaction, CancellationToken cancellationToken)
    {
        if (!agents.TryGet<IInteractionSource>(interaction.Origin.Source, out var source)
            || channels.Default is not { } channel
            || !channel.Capabilities.HasFlag(ChannelCapabilities.Decisions))
            return InteractionOutcome.Unsupported;

        var correlation = tokens.Issue(interaction, _options.RequestTimeToLive);
        var asked = await channel.AskAsync(interaction, correlation, () => source.IsPending(interaction), cancellationToken);
        if (asked.Reply is null)
            return asked.Failure;

        var validated = validator.Validate(interaction, correlation, asked.Reply, () => source.IsPending(interaction));
        if (validated.Outcome != InteractionOutcome.Accepted || validated.Answer is null)
            return validated.Outcome;

        return await source.ResolveAsync(interaction, validated.Answer, cancellationToken) switch
        {
            DispatchStatus.Accepted => InteractionOutcome.Accepted,
            DispatchStatus.Rejected => InteractionOutcome.RuntimeRequestGone,
            _ => InteractionOutcome.Unconfirmed,
        };
    }

    /// <summary>Identificador curto e nao reversivel do pedido, para correlacao em logs sem expor ids.</summary>
    internal static string Fingerprint(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 6).ToLowerInvariant();

    [LoggerMessage(EventId = 2101, Level = LogLevel.Information, Message = "Pedido {Kind} {Fingerprint} da fonte {Source} finalizado com resultado {Outcome}.")]
    private partial void LogOutcome(InteractionKind kind, string fingerprint, string source, InteractionOutcome outcome);
}
