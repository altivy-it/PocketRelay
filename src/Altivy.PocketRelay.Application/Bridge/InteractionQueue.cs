using System.Threading.Channels;
using Altivy.PocketRelay.Domain.Interactions;

namespace Altivy.PocketRelay.Application.Bridge;

/// <summary>
/// Fila entre as fontes e o despachante do Teams. Limitada: quando cheia, a fonte espera
/// (backpressure) em vez de descartar pedidos.
/// </summary>
internal interface IInteractionQueue
{
    ChannelReader<PendingInteraction> Reader { get; }

    /// <summary>Enfileira o pedido, aguardando espaco se a fila estiver cheia.</summary>
    /// <param name="interaction">Pedido pendente com <see cref="PendingInteraction.Origin"/> preenchida.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    /// <returns>Tarefa concluida quando o pedido estiver na fila.</returns>
    ValueTask EnqueueAsync(PendingInteraction interaction, CancellationToken cancellationToken);
}

internal sealed class InteractionQueue : IInteractionQueue
{
    public const int Capacity = 256;

    private readonly Channel<PendingInteraction> _channel = Channel.CreateBounded<PendingInteraction>(
        new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });

    public ChannelReader<PendingInteraction> Reader => _channel.Reader;

    public ValueTask EnqueueAsync(PendingInteraction interaction, CancellationToken cancellationToken) =>
        _channel.Writer.WriteAsync(interaction, cancellationToken);
}
