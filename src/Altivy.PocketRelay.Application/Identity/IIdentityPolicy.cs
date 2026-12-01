using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Application.Identity;

/// <summary>Decide quem pode responder pedidos e conduzir sessoes pelo canal.</summary>
internal interface IIdentityPolicy
{
    /// <summary>Indica se a identidade autenticada pelo canal esta autorizada.</summary>
    bool IsAuthorized(ChannelIdentity identity);
}

/// <summary>Respondente unico de <c>Relay:Responder</c> (object ID e tenant Entra), ate o pareamento por canal (S2-07).</summary>
internal sealed class ResponderIdentityPolicy(IOptions<RelayOptions> options) : IIdentityPolicy
{
    private readonly ResponderOptions _responder = options.Value.Responder;

    public bool IsAuthorized(ChannelIdentity identity) =>
        SameId(identity.UserId, _responder.AllowedObjectId) && SameId(identity.TenantId, _responder.AllowedTenantId);

    private static bool SameId(string? actual, string expected) =>
        Guid.TryParse(actual, out var left) && Guid.TryParse(expected, out var right) && left == right;
}
