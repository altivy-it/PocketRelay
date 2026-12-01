using System.Threading.Channels;
using Altivy.PocketRelay.Domain.Conversation;

namespace Altivy.PocketRelay.Application.Conversation;

/// <summary>
/// Eventos de conversa publicados pelos conectores de agente e consumidos pelo roteador, que os
/// entrega aos canais. Limitado: quando cheio, o conector espera em vez de descartar eventos.
/// </summary>
internal interface IConversationBus
{
    ChannelReader<ConversationEvent> Reader { get; }

    ValueTask PublishAsync(ConversationEvent conversationEvent, CancellationToken cancellationToken);
}

internal sealed class ConversationBus : IConversationBus
{
    public const int Capacity = 1024;

    private readonly Channel<ConversationEvent> _channel = Channel.CreateBounded<ConversationEvent>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    public ChannelReader<ConversationEvent> Reader => _channel.Reader;

    public ValueTask PublishAsync(ConversationEvent conversationEvent, CancellationToken cancellationToken) =>
        _channel.Writer.WriteAsync(conversationEvent, cancellationToken);
}
