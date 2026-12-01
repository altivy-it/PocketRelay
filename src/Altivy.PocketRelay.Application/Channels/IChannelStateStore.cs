namespace Altivy.PocketRelay.Application.Channels;

/// <summary>
/// Estado pequeno e duravel de um conector de canal (ex.: cartao de composicao aberto no Teams),
/// recuperado apos reinicio do Relay.
/// </summary>
internal interface IChannelStateStore
{
    Task<string?> GetStateAsync(string channel, string key, CancellationToken cancellationToken);

    Task SetStateAsync(string channel, string key, string value, CancellationToken cancellationToken);

    Task DeleteStateAsync(string channel, string key, CancellationToken cancellationToken);
}
