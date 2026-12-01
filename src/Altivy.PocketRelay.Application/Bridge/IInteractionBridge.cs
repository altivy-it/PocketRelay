using Altivy.PocketRelay.Domain.Interactions;

namespace Altivy.PocketRelay.Application.Bridge;

/// <summary>
/// Conduz um pedido pendente pelo ciclo completo: cartao no Teams, espera pela resposta assincrona
/// do Workflow, validacao e devolucao ao mesmo pedido na fonte de origem.
/// </summary>
internal interface IInteractionBridge
{
    /// <summary>Processa um pedido pendente ate resolucao, expiracao ou indisponibilidade.</summary>
    /// <param name="interaction">Pedido pendente, com a fonte em <see cref="PendingInteraction.Origin"/>.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    /// <returns>Resultado final do contrato de resposta.</returns>
    Task<InteractionOutcome> ProcessAsync(PendingInteraction interaction, CancellationToken cancellationToken);
}
