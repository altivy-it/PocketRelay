using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Domain.Interactions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Bridge;

[Trait("Category", "Unit")]
public sealed class InteractionDispatcherTest
{
    private readonly InteractionQueue _queue = new();
    private readonly Mock<IInteractionBridge> _bridge = new();
    private readonly TaskCompletionSource<InteractionOutcome> _release = new();
    private readonly List<string> _processed = [];

    public InteractionDispatcherTest() =>
        _ = _bridge.Setup(bridge => bridge.ProcessAsync(It.IsAny<PendingInteraction>(), It.IsAny<CancellationToken>()))
            .Callback<PendingInteraction, CancellationToken>((interaction, _) =>
            {
                lock (_processed)
                    _processed.Add(InteractionDispatcher.InFlightKey(interaction));
            })
            .Returns(_release.Task);

    [Fact]
    public async Task SameRequestFromSameSourceIsProcessedOnceWhileInFlight()
    {
        using var dispatcher = Dispatcher();
        await dispatcher.StartAsync(CancellationToken.None);

        await _queue.EnqueueAsync(TestData.ToolConfirmation(), CancellationToken.None);
        await _queue.EnqueueAsync(TestData.ToolConfirmation(), CancellationToken.None);
        await _queue.EnqueueAsync(TestData.Input(), CancellationToken.None);
        await WaitUntil(() => Processed().Count == 2);
        dispatcher.InFlightCount.ShouldBe(2);

        _release.SetResult(InteractionOutcome.Accepted);
        await WaitUntil(() => dispatcher.InFlightCount == 0);
        await dispatcher.StopAsync(CancellationToken.None);

        Processed().ShouldBe(["vscode/ToolConfirmation:tool-1", "vscode/InputRequest:req-1"], ignoreOrder: true);
    }

    [Fact]
    public async Task SameIdFromAnotherSourceIsIndependent()
    {
        using var dispatcher = Dispatcher();
        await dispatcher.StartAsync(CancellationToken.None);

        await _queue.EnqueueAsync(TestData.ToolConfirmation(), CancellationToken.None);
        await _queue.EnqueueAsync(TestData.ToolConfirmation() with { Origin = TestData.Origin with { Source = "claude-tmux" } }, CancellationToken.None);
        await WaitUntil(() => Processed().Count == 2);

        _release.SetResult(InteractionOutcome.Accepted);
        await dispatcher.StopAsync(CancellationToken.None);
        Processed().ShouldBe(["vscode/ToolConfirmation:tool-1", "claude-tmux/ToolConfirmation:tool-1"], ignoreOrder: true);
    }

    private InteractionDispatcher Dispatcher() =>
        new(_queue, _bridge.Object, TestData.Wrap(TestData.Options()), NullLogger<InteractionDispatcher>.Instance);

    private List<string> Processed()
    {
        lock (_processed)
            return [.. _processed];
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }
}
