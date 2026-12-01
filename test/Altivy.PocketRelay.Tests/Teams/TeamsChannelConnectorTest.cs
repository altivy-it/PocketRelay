using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Channels.Teams;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Teams;

[Trait("Category", "Unit")]
public sealed class TeamsChannelConnectorTest
{
    private static readonly Uri s_location = new("https://poll.example.test/runs/1");
    private static readonly DateTimeOffset s_at = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private readonly Mock<IWorkflowWebhookClient> _webhook = new();
    private IssuedCorrelation _correlation = new("token-opaco", "nonce", DateTimeOffset.UtcNow.AddMinutes(15));
    private bool _pending = true;

    public TeamsChannelConnectorTest() =>
        _ = _webhook.Setup(client => client.PostAsync(It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookDelivery(WebhookDeliveryStatus.AwaitingResponse, s_location, 202));

    [Fact]
    public async Task ReplyIsReadFromWorkflowResponseAfterRunning()
    {
        _ = _webhook.SetupSequence(client => client.PollAsync(s_location, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkflowPollResult(WorkflowPollStatus.Running, null, null, 202))
            .ReturnsAsync(Completed("approve"));

        var result = await AskAsync();

        result.Failure.ShouldBe(InteractionOutcome.Accepted);
        result.Reply!.Responder.ShouldBe(new Altivy.PocketRelay.Domain.Sessions.ChannelIdentity("teams", TestData.ObjectId, TestData.TenantId));
        result.Reply.CorrelationToken.ShouldBe("token-opaco");
        result.Reply.Decision.ShouldBe("approve");
    }

    [Fact]
    public async Task RequestResolvedElsewhereStopsPolling()
    {
        _pending = false;

        (await AskAsync()).Failure.ShouldBe(InteractionOutcome.RuntimeRequestGone);
        _webhook.Verify(client => client.PollAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DryRunNeverCallsWorkflow()
    {
        (await AskAsync(options => options.DryRun = true)).Failure.ShouldBe(InteractionOutcome.DryRun);
        _webhook.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UnsupportedRequestIsNotPublished()
    {
        (await AskAsync(interaction: TestData.Input() with { RequiresExternalUrl = true })).Failure.ShouldBe(InteractionOutcome.Unsupported);
        _webhook.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("AcceptedWithoutReturn")]
    [InlineData("Unavailable")]
    [InlineData("Rejected")]
    public async Task DeliveryWithoutReturnPathIsUnavailable(string status)
    {
        _ = _webhook.Setup(client => client.PostAsync(It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookDelivery(Enum.Parse<WebhookDeliveryStatus>(status), null, 200));

        (await AskAsync()).Failure.ShouldBe(InteractionOutcome.DeliveryUnavailable);
    }

    [Fact]
    public async Task TransportFailureOnPostIsUnavailable()
    {
        _ = _webhook.Setup(client => client.PostAsync(It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("falha"));

        (await AskAsync()).Failure.ShouldBe(InteractionOutcome.DeliveryUnavailable);
    }

    [Fact]
    public async Task FailedRunIsUnavailable()
    {
        _ = _webhook.Setup(client => client.PollAsync(s_location, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkflowPollResult(WorkflowPollStatus.Failed, null, null, 500));

        (await AskAsync()).Failure.ShouldBe(InteractionOutcome.DeliveryUnavailable);
    }

    [Fact]
    public async Task MalformedResponseIsInvalid()
    {
        _ = _webhook.Setup(client => client.PollAsync(s_location, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkflowPollResult(WorkflowPollStatus.Completed, """{"responder":{}}""", null, 200));

        (await AskAsync()).Failure.ShouldBe(InteractionOutcome.Invalid);
    }

    [Fact]
    public async Task NoResponseBeforeDeadlineExpires()
    {
        _correlation = _correlation with { ExpiresAt = DateTimeOffset.UtcNow.AddMilliseconds(80) };
        _ = _webhook.Setup(client => client.PollAsync(s_location, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkflowPollResult(WorkflowPollStatus.Running, null, null, 202));

        (await AskAsync()).Failure.ShouldBe(InteractionOutcome.Expired);
    }

    [Fact]
    public async Task ContinuationsArePostedBeforeTheInteractiveCard()
    {
        var kinds = RecordKinds();
        _ = _webhook.Setup(client => client.PollAsync(s_location, It.IsAny<CancellationToken>())).ReturnsAsync(Completed("approve"));

        var result = await AskAsync(Continuation, TestData.ToolConfirmation(message: string.Join('\n', Enumerable.Repeat(new string('x', 200), 60))));

        _ = result.Reply.ShouldNotBeNull();
        kinds.Count.ShouldBeGreaterThan(2);
        kinds[..^1].ShouldAllBe(kind => kind == CardKinds.Info);
        kinds[^1].ShouldBe(CardKinds.Interaction);
    }

    [Fact]
    public async Task FailedContinuationStopsBeforeInteractiveCard()
    {
        _ = _webhook.Setup(client => client.PostAsync(It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookDelivery(WebhookDeliveryStatus.Rejected, null, 400));

        (await AskAsync(Continuation, TestData.ToolConfirmation(message: new string('x', 12_000)))).Failure.ShouldBe(InteractionOutcome.DeliveryUnavailable);
        _webhook.Verify(client => client.PostAsync(It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OversizedContentWithoutContinuationIsUnsupported()
    {
        (await AskAsync(options => options.Cards.MaxCardBytes = 4_000, TestData.ToolConfirmation(message: new string('x', 12_000))))
            .Failure.ShouldBe(InteractionOutcome.Unsupported);
        _webhook.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task NoticesArePostedAsInfoCardsInOrder()
    {
        var kinds = RecordKinds();
        var text = string.Join('\n', Enumerable.Repeat(new string('y', 200), 60));

        var delivery = await Connector(options =>
            {
                options.Cards.MaxCardBytes = 4_000;
                options.Workflow.InfoBranch = true;
            })
            .SendAsync(new AgentText(new string('a', 32), s_at, text, Final: true), "chat", CancellationToken.None);

        delivery.ShouldBe(ChannelDelivery.Delivered);
        kinds.Count.ShouldBeGreaterThan(1);
        kinds.ShouldAllBe(kind => kind == CardKinds.Info);
    }

    [Fact]
    public async Task NonNoticeEventsAndDryRunAreNotPosted()
    {
        var connector = Connector(options => options.Workflow.InfoBranch = true);
        (await connector.SendAsync(new PermissionRequest("s1", s_at, TestData.ToolConfirmation()), "chat", CancellationToken.None))
            .ShouldBe(ChannelDelivery.Unsupported);
        (await Connector(options =>
            {
                options.DryRun = true;
                options.Workflow.InfoBranch = true;
            }).SendAsync(new TurnCompleted("s1", s_at, null, null), "chat", CancellationToken.None))
            .ShouldBe(ChannelDelivery.DryRun);
        _webhook.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FailedNoticeIsUnavailable()
    {
        _ = _webhook.Setup(client => client.PostAsync(It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookDelivery(WebhookDeliveryStatus.Rejected, null, 400));

        (await Connector(options => options.Workflow.InfoBranch = true).SendAsync(new AgentError("s1", s_at, "falhou"), "chat", CancellationToken.None))
            .ShouldBe(ChannelDelivery.Unavailable);
    }

    [Fact]
    public async Task NoticesAreNotPostedWithoutInfoBranch()
    {
        (await Connector().SendAsync(new AgentError("s1", s_at, "falhou"), "chat", CancellationToken.None)).ShouldBe(ChannelDelivery.Unsupported);
        _webhook.VerifyNoOtherCalls();
    }

    [Fact]
    public void CapabilitiesFollowWorkflowOptions()
    {
        Connector().Capabilities.ShouldBe(ChannelCapabilities.Decisions);
        Connector(options =>
        {
            options.Workflow.InfoBranch = true;
            options.Workflow.Composer = true;
        }).Capabilities.ShouldBe(ChannelCapabilities.Decisions | ChannelCapabilities.Notifications | ChannelCapabilities.FreeText);
    }

    [Theory]
    [InlineData("nao-json")]
    [InlineData("""{"responder":{}}""")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"responder":"x","data":{}}""")]
    [InlineData("""{"responder":{},"data":"x"}""")]
    public void ReplyOutsideContractIsNotParsed(string body)
    {
        TeamsChannelConnector.TryParseReply(body, "teams", out _).ShouldBeFalse();
    }

    private static void Continuation(RelayOptions options)
    {
        options.Cards.MaxCardBytes = 4_000;
        options.Cards.Continuation = true;
    }

    private Task<ChannelAskResult> AskAsync(Action<RelayOptions>? configure = null, PendingInteraction? interaction = null) =>
        Connector(configure).AskAsync(interaction ?? TestData.ToolConfirmation(), _correlation, () => _pending, CancellationToken.None);

    private TeamsChannelConnector Connector(Action<RelayOptions>? configure = null)
    {
        var options = TestData.Wrap(TestData.Options(options =>
        {
            options.Workflow.PollInterval = TimeSpan.FromMilliseconds(5);
            configure?.Invoke(options);
        }));
        var poller = new WorkflowPoller(_webhook.Object, TimeProvider.System, options, NullLogger<WorkflowPoller>.Instance);
        return new TeamsChannelConnector(new AdaptiveCardBuilder(options), poller, options, NullLogger<TeamsChannelConnector>.Instance);
    }

    // Workflow com ramo informativo: info responde 200 sem retorno; interaction responde 202 + Location.
    private List<string> RecordKinds()
    {
        var kinds = new List<string>();
        _ = _webhook.Setup(client => client.PostAsync(It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((JsonObject payload, CancellationToken _) =>
            {
                var kind = payload["relay"]!["kind"]!.GetValue<string>();
                kinds.Add(kind);
                return kind == CardKinds.Info
                    ? new WebhookDelivery(WebhookDeliveryStatus.AcceptedWithoutReturn, null, 200)
                    : new WebhookDelivery(WebhookDeliveryStatus.AwaitingResponse, s_location, 202);
            });
        return kinds;
    }

    private static WorkflowPollResult Completed(string decision) =>
        new(WorkflowPollStatus.Completed, $$$"""
            {"responder":{"objectId":"{{{TestData.ObjectId}}}","tenantId":"{{{TestData.TenantId}}}"},
             "data":{"correlationToken":"token-opaco","decision":"{{{decision}}}"}}
            """, null, 200);
}
