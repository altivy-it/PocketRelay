using System.Text.Json.Nodes;
using Altivy.PocketRelay.Agents.AgentHost;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Domain.Interactions;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.AgentHost;

[Trait("Category", "Unit")]
public sealed class AgentHostSourceTest
{
    private readonly Mock<IAgentHostSession> _session = new();
    private readonly Mock<IPendingInteractionTracker> _tracker = new();
    private readonly AgentHostSource _source;

    public AgentHostSourceTest()
    {
        _ = _tracker.SetupGet(tracker => tracker.SourceName).Returns("vscode");
        _source = new AgentHostSource(_session.Object, _tracker.Object);
    }

    [Fact]
    public void NameAndPendingStateComeFromTracker()
    {
        _ = _tracker.Setup(tracker => tracker.IsPending("ToolConfirmation:tool-1")).Returns(true);

        _source.Name.ShouldBe("vscode");
        _source.Type.ShouldBe("agent-host");
        _source.Capabilities.ShouldBe(AgentCapabilities.Approvals | AgentCapabilities.Questions);
        _source.IsPending(TestData.ToolConfirmation()).ShouldBeTrue();
        _source.IsPending(TestData.ToolConfirmation("tool-9")).ShouldBeFalse();
    }

    [Fact]
    public void ApproveAndDenyBecomeToolCallConfirmed()
    {
        AgentHostSource.ToAction(TestData.ToolConfirmation(), new InteractionAnswer(InteractionDecisions.Approve, null))!.ToJsonString()
            .ShouldBe("""{"type":"chat/toolCallConfirmed","turnId":"turn-1","toolCallId":"tool-1","approved":true,"confirmed":"user-action"}""");

        var denied = AgentHostSource.ToAction(TestData.ToolConfirmation(), new InteractionAnswer(InteractionDecisions.Deny, null))!;
        denied["approved"]!.GetValue<bool>().ShouldBeFalse();
        denied["reason"]!.GetValue<string>().ShouldBe("denied");
    }

    [Fact]
    public void AcceptedAnswersBecomeInputCompleted()
    {
        var answers = JsonNode.Parse("""{"env":{"state":"submitted","value":{"kind":"selected","value":"b"}}}""")!.AsObject();

        AgentHostSource.ToAction(TestData.Input(), new InteractionAnswer(InteractionDecisions.Accept, answers))!.ToJsonString()
            .ShouldBe("""{"type":"chat/inputCompleted","requestId":"req-1","response":"accept","answers":{"env":{"state":"submitted","value":{"kind":"selected","value":"b"}}}}""");
        AgentHostSource.ToAction(TestData.Input(), new InteractionAnswer(InteractionDecisions.Cancel, null))!["response"]!
            .GetValue<string>().ShouldBe("cancel");
    }

    [Fact]
    public void AnswerThatDoesNotApplyIsNotDispatched()
    {
        AgentHostSource.ToAction(TestData.ToolConfirmation(), new InteractionAnswer(InteractionDecisions.Accept, null)).ShouldBeNull();
        AgentHostSource.ToAction(TestData.ToolConfirmation() with { TurnId = null }, new InteractionAnswer(InteractionDecisions.Approve, null)).ShouldBeNull();
        AgentHostSource.ToAction(TestData.Input(), new InteractionAnswer(InteractionDecisions.Approve, null)).ShouldBeNull();
        AgentHostSource.ToAction(TestData.Input(), new InteractionAnswer(InteractionDecisions.Accept, null)).ShouldBeNull();
    }

    [Fact]
    public async Task ResolveDispatchesActionThroughSession()
    {
        JsonObject? dispatched = null;
        _ = _session.Setup(session => session.DispatchAsync(It.IsAny<JsonObject>(), It.IsAny<CancellationToken>()))
            .Callback<JsonObject, CancellationToken>((action, _) => dispatched = action)
            .ReturnsAsync(DispatchStatus.Accepted);

        var status = await _source.ResolveAsync(TestData.ToolConfirmation(), new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None);

        status.ShouldBe(DispatchStatus.Accepted);
        dispatched!["type"]!.GetValue<string>().ShouldBe("chat/toolCallConfirmed");
    }

    [Fact]
    public async Task ResolveRejectsAnswerWithoutAction()
    {
        var status = await _source.ResolveAsync(TestData.Input(), new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None);

        status.ShouldBe(DispatchStatus.Rejected);
        _session.VerifyNoOtherCalls();
    }
}
