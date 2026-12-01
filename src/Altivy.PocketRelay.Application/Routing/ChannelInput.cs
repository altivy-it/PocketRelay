using System.Threading.Channels;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Application.Routing;

/// <summary>Mensagem ou comando digitado pelo usuario numa conversa do canal.</summary>
/// <param name="Channel">Nome do conector de canal.</param>
/// <param name="ConversationId">Conversa no canal (chat, thread ou chat do bot).</param>
/// <param name="Sender">Identidade autenticada pelo canal (nunca o nome exibido).</param>
/// <param name="Text">Texto completo; comandos comecam com <c>/</c>.</param>
/// <param name="At">Momento do recebimento (UTC).</param>
internal sealed record ChannelInput(string Channel, string ConversationId, ChannelIdentity Sender, string Text, DateTimeOffset At);

/// <summary>Fila de entradas dos canais para o roteador. Limitada: o canal espera quando cheia.</summary>
internal interface IChannelInputQueue
{
    ChannelReader<ChannelInput> Reader { get; }

    ValueTask EnqueueAsync(ChannelInput input, CancellationToken cancellationToken);
}

internal sealed class ChannelInputQueue : IChannelInputQueue
{
    public const int Capacity = 256;

    private readonly Channel<ChannelInput> _channel = Channel.CreateBounded<ChannelInput>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    public ChannelReader<ChannelInput> Reader => _channel.Reader;

    public ValueTask EnqueueAsync(ChannelInput input, CancellationToken cancellationToken) =>
        _channel.Writer.WriteAsync(input, cancellationToken);
}
