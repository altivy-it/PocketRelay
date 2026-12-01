using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Application.Identity;

/// <summary>Identidade autorizada por pareamento (código exibido no host).</summary>
/// <param name="Identity">Canal, id do usuário no canal e tenant, quando houver.</param>
/// <param name="PairedAt">Momento do pareamento (UTC).</param>
internal sealed record PairedIdentity(ChannelIdentity Identity, DateTimeOffset PairedAt);

/// <summary>Identidades pareadas, persistidas no banco do Relay.</summary>
internal interface IIdentityStore
{
    Task<IReadOnlyList<PairedIdentity>> ListIdentitiesAsync(CancellationToken cancellationToken);

    Task AddIdentityAsync(PairedIdentity identity, CancellationToken cancellationToken);

    Task<bool> RemoveIdentityAsync(ChannelIdentity identity, CancellationToken cancellationToken);
}
