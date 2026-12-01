using Altivy.PocketRelay.Application.Channels;

namespace Altivy.PocketRelay.Application.Presence;

/// <summary>
/// Modo ausente: com ele ligado, as sessões do agente abertas no terminal enviam avisos e pedidos
/// de permissão ao canal (S3-07). Começa desligado e é alternado por <c>/ausente</c> e
/// <c>/presente</c>; o estado sobrevive a reinícios do Relay.
/// </summary>
internal interface IPresenceState
{
    Task<bool> IsAwayAsync(CancellationToken cancellationToken);

    Task SetAwayAsync(bool away, CancellationToken cancellationToken);
}

internal sealed class PresenceState(IChannelStateStore store) : IPresenceState
{
    internal const string StateChannel = "relay";
    internal const string StateKey = "away";

    // 0 = ainda não lido do banco, 1 = presente, 2 = ausente.
    private int _state;

    public async Task<bool> IsAwayAsync(CancellationToken cancellationToken)
    {
        var state = Volatile.Read(ref _state);
        if (state == 0)
        {
            state = await store.GetStateAsync(StateChannel, StateKey, cancellationToken) == "true" ? 2 : 1;
            _ = Interlocked.CompareExchange(ref _state, state, 0);
        }

        return Volatile.Read(ref _state) == 2;
    }

    public async Task SetAwayAsync(bool away, CancellationToken cancellationToken)
    {
        if (away)
            await store.SetStateAsync(StateChannel, StateKey, "true", cancellationToken);
        else
            await store.DeleteStateAsync(StateChannel, StateKey, cancellationToken);

        Volatile.Write(ref _state, away ? 2 : 1);
    }
}
