using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Application.Routing;
using Altivy.PocketRelay.Channels.Teams;
using Altivy.PocketRelay.Domain.Sessions;
using Altivy.PocketRelay.Tests.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Teams;

[Trait("Category", "Unit")]
public sealed class TeamsComposerServiceTest
{
    private static readonly Uri s_location = new("https://poll.example.test/runs/composer");
    private readonly Mock<IWorkflowWebhookClient> _webhook = new();
    private readonly InMemoryChannelState _state = new();
    private readonly InMemorySessionStore _sessions = new();
    private readonly ChannelInputQueue _inputs = new();
    private readonly List<JsonObject> _posted = [];
    private readonly HealthRegistry _health = new(TimeProvider.System);

    public TeamsComposerServiceTest() =>
        _ = _webhook.Setup(client => client.PostAsync(It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .Callback<JsonObject, CancellationToken>((payload, _) => _posted.Add(payload))
            .ReturnsAsync(new WebhookDelivery(WebhookDeliveryStatus.AwaitingResponse, s_location, 202));

    [Fact]
    public async Task TypedMessageBecomesChannelInputFromAuthenticatedResponder()
    {
        RespondWith(token => Body(token, ComposerDecisions.Send, message: "rode os testes\n\tcom detalhe"));

        (await RunCycleAsync()).ShouldBe(ComposerCycle.Received);

        _inputs.Reader.TryRead(out var input).ShouldBeTrue();
        input!.Text.ShouldBe("rode os testes\n\tcom detalhe");
        input.Channel.ShouldBe("teams");
        input.ConversationId.ShouldBe(TeamsChannelConnector.ConversationId);
        input.Sender.ShouldBe(new ChannelIdentity("teams", TestData.ObjectId, TestData.TenantId));
        _state.Values.ShouldBeEmpty();
    }

    [Fact]
    public async Task ShortcutBecomesItsCommand()
    {
        RespondWith(token => Body(token, ComposerDecisions.Shortcut, command: "/status"));

        (await RunCycleAsync()).ShouldBe(ComposerCycle.Received);

        _inputs.Reader.TryRead(out var input).ShouldBeTrue();
        input!.Text.ShouldBe("/status");
    }

    [Theory]
    [InlineData("send", null, "")]
    [InlineData("shortcut", "/nova /etc", null)]
    [InlineData("outra", null, "oi")]
    public async Task EmptyMessageUnknownShortcutOrDecisionIsIgnored(string decision, string? command, string? message)
    {
        RespondWith(token => Body(token, decision, command: command, message: message));

        (await RunCycleAsync()).ShouldBe(ComposerCycle.Ignored);
        _inputs.Reader.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ReplyFromAnotherCardTokenIsIgnored()
    {
        RespondWith(_ => Body("token-de-outro-cartao", ComposerDecisions.Send, message: "oi"));

        (await RunCycleAsync()).ShouldBe(ComposerCycle.Ignored);
        _inputs.Reader.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task OpenComposerIsSavedAndResumedAfterRestart()
    {
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        await _state.SetStateAsync("teams", TeamsComposerService.StateKey, new OpenComposer(s_location, "token-salvo", expiresAt).ToJson(), CancellationToken.None);
        RespondWith(_ => Body("token-salvo", ComposerDecisions.Send, message: "continua"));

        (await RunCycleAsync()).ShouldBe(ComposerCycle.Received);

        _posted.ShouldBeEmpty();
        _inputs.Reader.TryRead(out var input).ShouldBeTrue();
        input!.Text.ShouldBe("continua");
    }

    [Fact]
    public async Task ExpiredSavedComposerIsDiscardedAndNewOneIsPosted()
    {
        await _state.SetStateAsync("teams", TeamsComposerService.StateKey,
            new OpenComposer(s_location, "velho", DateTimeOffset.UtcNow.AddMinutes(-1)).ToJson(), CancellationToken.None);
        RespondWith(token => Body(token, ComposerDecisions.Send, message: "oi"));

        (await RunCycleAsync()).ShouldBe(ComposerCycle.Received);

        _ = _posted.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task PostedCardShowsActiveSessionAndOffersShortcuts()
    {
        var session = AgentSession.Create("claude", "/home/u/projetos/api", DateTimeOffset.UnixEpoch);
        await _sessions.SaveAsync(session, CancellationToken.None);
        await _sessions.BindAsync(new ConversationBinding("teams", TeamsChannelConnector.ConversationId, session.Id, DateTimeOffset.UnixEpoch), CancellationToken.None);
        RespondWith(token => Body(token, ComposerDecisions.Send, message: "oi"));

        _ = await RunCycleAsync();

        var card = _posted.ShouldHaveSingleItem()["attachments"]![0]!["content"]!;
        card.ToJsonString().ShouldContain(session.ShortId);
        card["actions"]!.AsArray().Select(action => action!["title"]!.GetValue<string>())
            .ShouldBe(["Enviar", "Sessões", "Status", "Parar", "Terminal", "Ajuda"]);
        card["body"]!.AsArray().ShouldContain(item => item!["type"]!.GetValue<string>() == "Input.Text");
    }

    [Fact]
    public async Task FailedPostIsReportedAndNothingIsSaved()
    {
        _ = _webhook.Setup(client => client.PostAsync(It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookDelivery(WebhookDeliveryStatus.Rejected, null, 400));

        (await RunCycleAsync()).ShouldBe(ComposerCycle.Failed);
        _state.Values.ShouldBeEmpty();
        var health = _health.Snapshot().ShouldHaveSingleItem();
        health.Name.ShouldBe(TeamsComposerService.HealthComponent);
        health.State.ShouldBe(HealthState.Degraded);
    }

    [Fact]
    public async Task ExpiredComposerWithoutReplyIsReplacedNextCycle()
    {
        _ = _webhook.Setup(client => client.PollAsync(s_location, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkflowPollResult(WorkflowPollStatus.Running, null, null, 202));

        (await RunCycleAsync(options => options.Workflow.ComposerTimeToLive = TimeSpan.FromMilliseconds(60))).ShouldBe(ComposerCycle.Expired);
        _state.Values.ShouldBeEmpty();
    }

    [Fact]
    public async Task DiscardedCardStopsTheWaitAndIsNotKept()
    {
        _ = _webhook.Setup(client => client.PollAsync(s_location, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkflowPollResult(WorkflowPollStatus.Running, null, null, 202));
        using var service = Service();

        var cycle = service.RunCycleAsync(CancellationToken.None);
        await WaitUntilAsync(() => _state.Values.Count == 1);
        await TeamsComposerService.DiscardAsync(_state, "teams", CancellationToken.None);

        (await cycle.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(ComposerCycle.Discarded);
        _state.Values.ShouldBeEmpty();
    }

    [Fact]
    public async Task ReplacedCardStopsTheWaitWithoutDeletingTheNewRecord()
    {
        _ = _webhook.Setup(client => client.PollAsync(s_location, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkflowPollResult(WorkflowPollStatus.Running, null, null, 202));
        using var service = Service();

        var cycle = service.RunCycleAsync(CancellationToken.None);
        await WaitUntilAsync(() => _state.Values.Count == 1);
        var newer = new OpenComposer(new Uri("https://poll.example.test/runs/outro"), "token-novo", DateTimeOffset.UtcNow.AddHours(1)).ToJson();
        await _state.SetStateAsync("teams", TeamsComposerService.StateKey, newer, CancellationToken.None);

        (await cycle.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(ComposerCycle.Discarded);
        _state.Values.ShouldHaveSingleItem().Value.ShouldBe(newer);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condicao nao atingida.");

            await Task.Delay(5);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task DisabledOrDryRunNeverPosts(bool dryRun, bool composer)
    {
        using var service = Service(options =>
        {
            options.DryRun = dryRun;
            options.Workflow.Composer = composer;
        });

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;

        _webhook.VerifyNoOtherCalls();
    }

    private void RespondWith(Func<string, string> body) =>
        _ = _webhook.Setup(client => client.PollAsync(s_location, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new WorkflowPollResult(WorkflowPollStatus.Completed, body(CurrentToken()), null, 200));

    // Token do cartao publicado, ou o salvo quando o cartao foi retomado.
    private string CurrentToken() =>
        _posted.Count > 0
            ? _posted[^1]["attachments"]![0]!["content"]!["actions"]![0]!["data"]![ComposerKeys.Token]!.GetValue<string>()
            : "token-salvo";

    private async Task<ComposerCycle> RunCycleAsync(Action<RelayOptions>? configure = null)
    {
        using var service = Service(configure);
        return await service.RunCycleAsync(CancellationToken.None);
    }

    [Fact]
    public async Task NextComposerWaitsForQuietConversation()
    {
        var (service, poller) = QuietService();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var waiting = service.WaitForQuietAsync(CancellationToken.None);

        await Task.Delay(150);
        _ = await poller.TryPostAsync(new JsonObject(), CancellationToken.None);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));

        // O envio aos 150 ms reinicia a contagem de 200 ms de silencio.
        watch.ElapsedMilliseconds.ShouldBeGreaterThanOrEqualTo(330);
    }

    [Fact]
    public async Task BusySessionNeedsLongerQuiet()
    {
        var session = AgentSession.Create("claude", "/tmp", DateTimeOffset.UnixEpoch) with { Status = SessionStatus.Busy };
        await _sessions.SaveAsync(session, CancellationToken.None);
        await _sessions.BindAsync(new ConversationBinding("teams", TeamsChannelConnector.ConversationId, session.Id, DateTimeOffset.UnixEpoch), CancellationToken.None);
        var (service, _) = QuietService();
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await service.WaitForQuietAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        watch.ElapsedMilliseconds.ShouldBeGreaterThanOrEqualTo(600);
    }

    private (TeamsComposerService Service, WorkflowPoller Poller) QuietService()
    {
        var options = TestData.Wrap(TestData.Options(options => options.Workflow.Composer = true));
        var poller = new WorkflowPoller(_webhook.Object, TimeProvider.System, options, NullLogger<WorkflowPoller>.Instance);
        var service = new TeamsComposerService(
            new AdaptiveCardBuilder(options), poller, _inputs, _state, _sessions, new PresenceState(_state), TimeProvider.System, options, NullLogger<TeamsComposerService>.Instance)
        {
            SettleTick = TimeSpan.FromMilliseconds(10),
            IdleQuiet = TimeSpan.FromMilliseconds(200),
            BusyQuiet = TimeSpan.FromMilliseconds(600),
        };
        return (service, poller);
    }

    private TeamsComposerService Service(Action<RelayOptions>? configure = null)
    {
        var options = TestData.Wrap(TestData.Options(options =>
        {
            options.Workflow.Composer = true;
            options.Workflow.PollInterval = TimeSpan.FromMilliseconds(5);
            configure?.Invoke(options);
        }));
        var poller = new WorkflowPoller(_webhook.Object, TimeProvider.System, options, NullLogger<WorkflowPoller>.Instance);
        return new TeamsComposerService(
            new AdaptiveCardBuilder(options), poller, _inputs, _state, _sessions, new PresenceState(_state), TimeProvider.System, options, NullLogger<TeamsComposerService>.Instance, _health);
    }

    private static string Body(string token, string decision, string? command = null, string? message = null)
    {
        var data = new JsonObject { [ComposerKeys.Token] = token, [ComposerKeys.Decision] = decision };
        if (command is not null)
            data[ComposerKeys.Command] = command;

        if (message is not null)
            data[ComposerKeys.Message] = message;

        return new JsonObject
        {
            ["responder"] = new JsonObject { ["objectId"] = TestData.ObjectId, ["tenantId"] = TestData.TenantId },
            ["data"] = data,
        }.ToJsonString();
    }
}
