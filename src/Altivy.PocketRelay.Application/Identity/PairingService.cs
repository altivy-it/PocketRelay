using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Application.Identity;

internal enum PairingResult
{
    Paired = 1,
    AlreadyAuthorized = 2,
    Rejected = 3,
    Disabled = 4,
}

/// <summary>
/// Pareamento por código: <c>--pair</c> no host gera um código de 8 dígitos, de uso único e com
/// prazo; a pessoa envia <c>/parear &lt;código&gt;</c> pelo canal e sua identidade passa a ser
/// autorizada. O banco guarda só o hash do código; cinco tentativas erradas invalidam o código.
/// </summary>
internal sealed class PairingService(
    IChannelStateStore state,
    IdentityRegistry registry,
    TimeProvider timeProvider,
    IOptions<RelayOptions> options)
{
    internal const string StateChannel = "relay";
    internal const int MaxAttempts = 5;
    private readonly IdentityOptions _identity = options.Value.Identity;

    internal static string StateKey(string channel) => $"pairing:{channel}";

    /// <summary>Gera um código novo para o canal (substitui o anterior) e o devolve em claro.</summary>
    public async Task<(string Code, DateTimeOffset ExpiresAt)> IssueAsync(string channel, CancellationToken cancellationToken)
    {
        if (!_identity.Pairing)
            throw new InvalidOperationException("Pareamento desligado (Relay:Identity:Pairing=false).");

        var code = RandomNumberGenerator.GetInt32(0, 100_000_000).ToString("D8", CultureInfo.InvariantCulture);
        var expiresAt = timeProvider.GetUtcNow().Add(_identity.PairingCodeTimeToLive);
        var json = new JsonObject { ["hash"] = Hash(code), ["expiresAt"] = expiresAt, ["attempts"] = 0 };
        await state.SetStateAsync(StateChannel, StateKey(channel), json.ToJsonString(), cancellationToken);
        return (code, expiresAt);
    }

    public async Task<PairingResult> TryPairAsync(ChannelIdentity sender, string code, CancellationToken cancellationToken)
    {
        if (!_identity.Pairing)
            return PairingResult.Disabled;

        if (registry.IsAuthorized(sender))
            return PairingResult.AlreadyAuthorized;

        var key = StateKey(sender.Channel);
        if (Read(await state.GetStateAsync(StateChannel, key, cancellationToken)) is not { } pending)
            return PairingResult.Rejected;

        if (pending.ExpiresAt <= timeProvider.GetUtcNow())
        {
            await state.DeleteStateAsync(StateChannel, key, cancellationToken);
            return PairingResult.Rejected;
        }

        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(code.Trim())), Encoding.ASCII.GetBytes(pending.Hash)))
        {
            if (pending.Attempts + 1 >= MaxAttempts)
                await state.DeleteStateAsync(StateChannel, key, cancellationToken);
            else
                await state.SetStateAsync(StateChannel, key, new JsonObject
                {
                    ["hash"] = pending.Hash,
                    ["expiresAt"] = pending.ExpiresAt,
                    ["attempts"] = pending.Attempts + 1,
                }.ToJsonString(), cancellationToken);

            return PairingResult.Rejected;
        }

        await state.DeleteStateAsync(StateChannel, key, cancellationToken);
        await registry.AddAsync(new PairedIdentity(sender, timeProvider.GetUtcNow()), cancellationToken);
        return PairingResult.Paired;
    }

    private static string Hash(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    private static (string Hash, DateTimeOffset ExpiresAt, int Attempts)? Read(string? json)
    {
        if (json is null)
            return null;

        try
        {
            var root = JsonNode.Parse(json);
            return (root?["hash"]?.GetValue<string>() ?? string.Empty,
                root?["expiresAt"]?.GetValue<DateTimeOffset>() ?? DateTimeOffset.MinValue,
                root?["attempts"]?.GetValue<int>() ?? MaxAttempts);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
