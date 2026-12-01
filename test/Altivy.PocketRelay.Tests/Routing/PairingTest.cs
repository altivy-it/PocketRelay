using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Application.Routing;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Routing;

/// <summary>Pareamento por código (<c>--pair</c> e <c>/parear</c>) e gestão de identidades pelo canal.</summary>
[Trait("Category", "Unit")]
public sealed class PairingTest : IDisposable
{
    private static readonly ChannelIdentity s_owner = new("teams", TestData.ObjectId, TestData.TenantId);
    private readonly RecordingChannel _channel = new();
    private ConversationRouter? _router;
    private IdentityRegistry? _registry;
    private PairingService? _pairing;

    private InMemoryChannelState PairingState { get; } = new();

    private InMemoryIdentityStore Identities { get; } = new();

    private ManualTimeProvider Clock { get; } = new(DateTimeOffset.UnixEpoch);

    private Action<RelayOptions> ConfigurePairing { get; set; } = _ => { };

    private IdentityRegistry Registry => _registry ??= new IdentityRegistry(TestData.Wrap(TestData.Options()), Identities);

    private PairingService Pairing => _pairing ??= new PairingService(PairingState, Registry, Clock, TestData.Wrap(TestData.Options(ConfigurePairing)));

    public void Dispose() => _router?.Dispose();

    [Fact]
    public async Task StrangerPairsWithValidCodeAndIsAuthorizedAfterwards()
    {
        var stranger = s_owner with { UserId = "44444444-4444-4444-4444-444444444444" };
        var (code, _) = await Pairing.IssueAsync("teams", CancellationToken.None);

        await Router().HandleInputAsync(Input("/status", sender: stranger), CancellationToken.None);
        _channel.Sent.ShouldBeEmpty();

        await Router().HandleInputAsync(Input($"/parear {code}", sender: stranger), CancellationToken.None);
        _channel.LastNotice.ShouldStartWith($"Identidade {IdentityRegistry.ShortId(stranger)} pareada");
        Identities.Items.ShouldHaveSingleItem().Identity.ShouldBe(stranger);
        PairingState.Values.ShouldBeEmpty();

        await Router().HandleInputAsync(Input("/status", sender: stranger), CancellationToken.None);
        _channel.LastNotice.ShouldContain("Modo ausente");

        // Código de uso único: outra identidade não pareia com o mesmo código.
        var other = s_owner with { UserId = "55555555-5555-5555-5555-555555555555" };
        var sent = _channel.Sent.Count;
        await Router().HandleInputAsync(Input($"/parear {code}", sender: other), CancellationToken.None);
        _channel.Sent.Count.ShouldBe(sent);
        Registry.IsAuthorized(other).ShouldBeFalse();
    }

    [Fact]
    public async Task WrongCodesAreSilentAndFiveInvalidateTheCode()
    {
        var stranger = s_owner with { UserId = "44444444-4444-4444-4444-444444444444" };
        var (code, _) = await Pairing.IssueAsync("teams", CancellationToken.None);

        for (var attempt = 0; attempt < PairingService.MaxAttempts; attempt++)
            await Router().HandleInputAsync(Input("/parear 00000000", sender: stranger), CancellationToken.None);

        await Router().HandleInputAsync(Input($"/parear {code}", sender: stranger), CancellationToken.None);

        _channel.Sent.ShouldBeEmpty();
        Registry.IsAuthorized(stranger).ShouldBeFalse();
    }

    [Fact]
    public async Task ExpiredOrDisabledPairingIsRejected()
    {
        var stranger = s_owner with { UserId = "44444444-4444-4444-4444-444444444444" };
        var (code, _) = await Pairing.IssueAsync("teams", CancellationToken.None);
        Clock.Advance(TimeSpan.FromMinutes(11));

        (await Pairing.TryPairAsync(stranger, code, CancellationToken.None)).ShouldBe(PairingResult.Rejected);

        ConfigurePairing = options => options.Identity.Pairing = false;
        _pairing = null;
        (await Pairing.TryPairAsync(stranger, code, CancellationToken.None)).ShouldBe(PairingResult.Disabled);
        _ = await Should.ThrowAsync<InvalidOperationException>(() => Pairing.IssueAsync("teams", CancellationToken.None));
    }

    [Fact]
    public async Task IdentitiesAreListedAndPairedOnesCanBeForgotten()
    {
        var paired = s_owner with { UserId = "44444444-4444-4444-4444-444444444444" };
        await Registry.AddAsync(new PairedIdentity(paired, DateTimeOffset.UnixEpoch), CancellationToken.None);
        var shortId = IdentityRegistry.ShortId(paired);

        await Router().HandleInputAsync(Input("/identidades"), CancellationToken.None);
        _channel.LastNotice.ShouldContain("você, pela configuração");
        _channel.LastNotice.ShouldContain($"{shortId} teams, pareada em 1970-01-01 00:00 UTC");

        await Router().HandleInputAsync(Input("/parear 12345678"), CancellationToken.None);
        _channel.LastNotice.ShouldBe("Esta identidade já está autorizada.");

        await Router().HandleInputAsync(Input("/esquecer abc"), CancellationToken.None);
        _channel.LastNotice.ShouldContain("não encontrada");

        await Router().HandleInputAsync(Input($"/esquecer {shortId}"), CancellationToken.None);
        _channel.LastNotice.ShouldStartWith($"Identidade {shortId} removida");
        Registry.IsAuthorized(paired).ShouldBeFalse();
        Identities.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task PairedIdentitiesSurviveRestart()
    {
        await Registry.AddAsync(new PairedIdentity(s_owner with { UserId = "66666666-6666-6666-6666-666666666666" }, DateTimeOffset.UnixEpoch), CancellationToken.None);
        var restarted = new IdentityRegistry(TestData.Wrap(TestData.Options()), Identities);

        restarted.IsAuthorized(s_owner with { UserId = "66666666-6666-6666-6666-666666666666" }).ShouldBeFalse();
        await restarted.LoadAsync(CancellationToken.None);
        restarted.IsAuthorized(s_owner with { UserId = "66666666-6666-6666-6666-666666666666" }).ShouldBeTrue();
        restarted.IsConfigured(s_owner).ShouldBeTrue();
    }

    private ConversationRouter Router() => _router ??= new(
        new ChannelInputQueue(),
        new ConversationBus(),
        new InteractionQueue(),
        new InMemorySessionStore(),
        new AgentCatalog([]),
        new ChannelCatalog([_channel]),
        Registry,
        Pairing,
        new PresenceState(new InMemoryChannelState()),
        TimeProvider.System,
        TestData.Wrap(TestData.Options()),
        NullLogger<ConversationRouter>.Instance);

    private static ChannelInput Input(string text, ChannelIdentity? sender = null) =>
        new("teams", "chat-1", sender ?? s_owner, text, DateTimeOffset.UnixEpoch);
}
