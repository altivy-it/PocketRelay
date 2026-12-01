using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Interactions;

namespace Altivy.PocketRelay.Agents.AgentHost;

/// <summary>
/// Fonte de pedidos do Agent Host do VS Code (AHP). Usa a projecao do chat observado para saber
/// se o pedido continua pendente e traduz a resposta neutra para a acao AHP correspondente.
/// </summary>
internal sealed class AgentHostSource(IAgentHostSession session, IPendingInteractionTracker tracker) : IInteractionSource
{
    public string Name => tracker.SourceName;

    public string Type => SourceTypes.AgentHost;

    // Envio de mensagens ao chat por cliente adicional ainda nao confirmado no AHP (S5-01).
    public AgentCapabilities Capabilities => AgentCapabilities.Approvals | AgentCapabilities.Questions;

    public bool IsPending(PendingInteraction interaction) => tracker.IsPending(interaction.Key);

    public Task<DispatchStatus> ResolveAsync(PendingInteraction interaction, InteractionAnswer answer, CancellationToken cancellationToken)
    {
        var action = ToAction(interaction, answer);
        return action is null
            ? Task.FromResult(DispatchStatus.Rejected)
            : session.DispatchAsync(action, cancellationToken);
    }

    /// <summary>Monta <c>chat/toolCallConfirmed</c> ou <c>chat/inputCompleted</c>; <see langword="null"/> quando a resposta nao se aplica.</summary>
    internal static JsonObject? ToAction(PendingInteraction interaction, InteractionAnswer answer)
    {
        if (interaction.Kind == InteractionKind.ToolConfirmation)
        {
            if (string.IsNullOrEmpty(interaction.TurnId))
                return null;

            return answer.Decision switch
            {
                InteractionDecisions.Approve => AhpActionFactory.ToolCallConfirmed(interaction.TurnId, interaction.Id, approved: true),
                InteractionDecisions.Deny => AhpActionFactory.ToolCallConfirmed(interaction.TurnId, interaction.Id, approved: false),
                _ => null,
            };
        }

        return answer.Decision switch
        {
            InteractionDecisions.Accept when answer.Answers is not null => AhpActionFactory.InputCompleted(interaction.Id, InteractionDecisions.Accept, answer.Answers),
            InteractionDecisions.Decline or InteractionDecisions.Cancel => AhpActionFactory.InputCompleted(interaction.Id, answer.Decision, null),
            _ => null,
        };
    }
}
