using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Application.Routing;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Routing;

/// <summary>Modo ausente (<c>/ausente</c>, <c>/presente</c>) e avisos de sessões do terminal pelo roteador.</summary>
[Trait("Category", "Unit")]
public sealed class RouterPresenceTest : IDisposable
{
    private static readonly ChannelIdentity s_owner = new("teams", TestData.ObjectId, TestData.TenantId);
    private readonly RecordingChannel _channel = new();
    private ConversationRouter? _router;
    private IdentityRegistry? _registry;
    private PairingService? _pairing;

    private PresenceState Presence { get; } = new(new InMemoryChannelState());

    private InMemoryChannelState PairingState { get; } = new();

    private InMemoryIdentityStore Identities { get; } = new();

    private ManualTimeProvider Clock { get; } = new(DateTimeOffset.UnixEpoch);

    private Action<RelayOptions> ConfigurePairing { get; set; } = _ => { };

    private IdentityRegistry Registry => _registry ??= new IdentityRegistry(TestData.Wrap(TestData.Options()), Identities);

    private PairingService Pairing => _pairing ??= new PairingService(PairingState, Registry, Clock, TestData.Wrap(TestData.Options(ConfigurePairing)));

    public void Dispose() => _router?.Dispose();

    [Fact]
    public async Task AwayAndPresentToggleModeAndStatusShowsIt()
    {
        var router = Router();

        await router.HandleInputAsync(Input("/status"), CancellationToken.None);
        _channel.LastNotice.ShouldContain("Modo ausente: desligado.");

        await router.HandleInputAsync(Input("/ausente"), CancellationToken.None);
        _channel.LastNotice.ShouldStartWith("Modo ausente ligado");
        (await Presence.IsAwayAsync(CancellationToken.None)).ShouldBeTrue();
        await router.HandleInputAsync(Input("/status"), CancellationToken.None);
        _channel.LastNotice.ShouldContain("Modo ausente: ligado.");

        await router.HandleInputAsync(Input("/presente"), CancellationToken.None);
        _channel.LastNotice.ShouldStartWith("Modo ausente desligado");
        (await Presence.IsAwayAsync(CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task TerminalNoticeGoesToPrimaryConversationWithoutBinding()
    {
        var notice = new TerminalNotice("502ea45b-8276", DateTimeOffset.UnixEpoch, "Sessão do terminal concluiu o turno", "Feito.");

        await Router().HandleEventAsync(notice, CancellationToken.None);

        _channel.Sent.ShouldHaveSingleItem().ShouldBe((notice, "default"));
    }

    [Fact]
    public async Task NewCardCommandConfirmsANewComposer()
    {
        await Router().HandleInputAsync(Input("/novo-cartao"), CancellationToken.None);

        _channel.LastNotice.ShouldStartWith("Um cartão de composição novo chega em instantes");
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
        Presence,
        TimeProvider.System,
        TestData.Wrap(TestData.Options()),
        NullLogger<ConversationRouter>.Instance);

    private static ChannelInput Input(string text, ChannelIdentity? sender = null) =>
        new("teams", "chat-1", sender ?? s_owner, text, DateTimeOffset.UnixEpoch);
}
