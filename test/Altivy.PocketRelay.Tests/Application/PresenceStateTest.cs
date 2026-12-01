using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Tests.Routing;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Application;

[Trait("Category", "Unit")]
public sealed class PresenceStateTest
{
    [Fact]
    public async Task StartsPresentAndSurvivesRestart()
    {
        var store = new InMemoryChannelState();

        (await new PresenceState(store).IsAwayAsync(CancellationToken.None)).ShouldBeFalse();
        await new PresenceState(store).SetAwayAsync(true, CancellationToken.None);
        (await new PresenceState(store).IsAwayAsync(CancellationToken.None)).ShouldBeTrue();

        await new PresenceState(store).SetAwayAsync(false, CancellationToken.None);
        store.Values.ShouldBeEmpty();
        (await new PresenceState(store).IsAwayAsync(CancellationToken.None)).ShouldBeFalse();
    }
}
