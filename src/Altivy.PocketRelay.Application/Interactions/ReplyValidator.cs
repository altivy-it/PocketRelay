using System.Text.Json;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Domain.Interactions;

namespace Altivy.PocketRelay.Application.Interactions;

internal sealed record ValidatedReply(InteractionOutcome Outcome, InteractionAnswer? Answer);

/// <summary>
/// Valida a resposta bruta de qualquer canal contra o pedido original: referencia opaca (HMAC, prazo,
/// fonte, sessao), respondente autorizado, decisao e campos, estado na fonte e uso unico.
/// </summary>
internal interface IReplyValidator
{
    /// <summary>Valida a resposta e monta a resposta neutra correspondente.</summary>
    /// <param name="interaction">Pedido original.</param>
    /// <param name="correlation">Referencia emitida para o pedido.</param>
    /// <param name="reply">Resposta bruta do canal.</param>
    /// <param name="isStillPending">Indica se o pedido ainda esta pendente na fonte.</param>
    /// <returns>Resultado do contrato e, quando <see cref="InteractionOutcome.Accepted"/>, a resposta a entregar.</returns>
    ValidatedReply Validate(PendingInteraction interaction, IssuedCorrelation correlation, ChannelReply reply, Func<bool> isStillPending);
}

internal sealed class ReplyValidator(ICorrelationTokenService tokens, IIdentityPolicy identity) : IReplyValidator
{

    public ValidatedReply Validate(PendingInteraction interaction, IssuedCorrelation correlation, ChannelReply reply, Func<bool> isStillPending)
    {
        if (reply.Data.ValueKind != JsonValueKind.Object)
            return Fail(InteractionOutcome.Invalid);

        var tokenStatus = tokens.Validate(reply.CorrelationToken, interaction, correlation.Nonce);
        if (tokenStatus != TokenValidationStatus.Valid)
            return Fail(MapTokenStatus(tokenStatus));

        if (!identity.IsAuthorized(reply.Responder))
            return Fail(InteractionOutcome.Forbidden);

        var answer = BuildAnswer(interaction, reply.Decision, reply.Data);
        if (answer is null)
            return Fail(InteractionOutcome.Invalid);

        if (!isStillPending())
            return Fail(InteractionOutcome.RuntimeRequestGone);

        return tokens.TryConsume(correlation.Nonce)
            ? new ValidatedReply(InteractionOutcome.Accepted, answer)
            : Fail(InteractionOutcome.Duplicate);
    }

    internal static InteractionAnswer? BuildAnswer(PendingInteraction interaction, string? decision, JsonElement data)
    {
        if (interaction.Kind == InteractionKind.ToolConfirmation)
        {
            return decision switch
            {
                InteractionDecisions.Approve => new InteractionAnswer(InteractionDecisions.Approve, null),
                InteractionDecisions.Deny => new InteractionAnswer(InteractionDecisions.Deny, null),
                _ => null,
            };
        }

        return decision switch
        {
            InteractionDecisions.Accept => AnswerMapper.TryMap(interaction, data, out var answers)
                ? new InteractionAnswer(InteractionDecisions.Accept, answers)
                : null,
            InteractionDecisions.Decline or InteractionDecisions.Cancel => new InteractionAnswer(decision, null),
            _ => null,
        };
    }

    private static InteractionOutcome MapTokenStatus(TokenValidationStatus status) => status switch
    {
        TokenValidationStatus.Expired => InteractionOutcome.Expired,
        TokenValidationStatus.Mismatch => InteractionOutcome.StaleContext,
        _ => InteractionOutcome.Invalid,
    };

    private static ValidatedReply Fail(InteractionOutcome outcome) => new(outcome, null);
}
