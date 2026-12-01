using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Application.Identity;

/// <summary>
/// Quem pode falar com o Relay: as identidades configuradas (<c>Relay:Responder</c>, para o canal
/// Teams) e as pareadas por código. As pareadas ficam no banco e em memória, para a checagem
/// síncrona das respostas dos cartões; <see cref="LoadAsync"/> carrega na partida.
/// </summary>
internal sealed class IdentityRegistry(IOptions<RelayOptions> options, IIdentityStore store) : IIdentityPolicy
{
    private readonly ResponderIdentityPolicy _configured = new(options);
    private readonly ConcurrentDictionary<string, PairedIdentity> _paired = new(StringComparer.Ordinal);

    public bool IsAuthorized(ChannelIdentity identity) =>
        _configured.IsAuthorized(identity) || _paired.ContainsKey(Key(identity));

    /// <summary>Indica se a identidade vem da configuração (não pode ser removida pelo canal).</summary>
    public bool IsConfigured(ChannelIdentity identity) => _configured.IsAuthorized(identity);

    public IReadOnlyList<PairedIdentity> Paired => [.. _paired.Values.OrderBy(item => item.PairedAt)];

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        foreach (var identity in await store.ListIdentitiesAsync(cancellationToken))
            _paired[Key(identity.Identity)] = identity;
    }

    public async Task AddAsync(PairedIdentity identity, CancellationToken cancellationToken)
    {
        await store.AddIdentityAsync(identity, cancellationToken);
        _paired[Key(identity.Identity)] = identity;
    }

    public async Task<bool> RemoveAsync(ChannelIdentity identity, CancellationToken cancellationToken)
    {
        var removed = await store.RemoveIdentityAsync(identity, cancellationToken);
        return _paired.TryRemove(Key(identity), out _) || removed;
    }

    /// <summary>Prefixo curto e estável do id, para listas e logs sem expor o id completo.</summary>
    public static string ShortId(ChannelIdentity identity) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key(identity))))[..8];

    private static string Key(ChannelIdentity identity) =>
        $"{identity.Channel}\n{identity.UserId.Trim().ToLowerInvariant()}\n{identity.TenantId?.Trim().ToLowerInvariant()}";
}
