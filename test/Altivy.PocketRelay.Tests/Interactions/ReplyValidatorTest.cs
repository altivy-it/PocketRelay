using System.Text;
using System.Text.Json;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Interactions;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Interactions;

[Trait("Category", "Unit")]
public sealed class ReplyValidatorTest
{
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly CorrelationTokenService _tokens;
    private readonly ReplyValidator _validator;

    public ReplyValidatorTest()
    {
        _tokens = new CorrelationTokenService(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef"), _time);
        _validator = new ReplyValidator(_tokens, new ResponderIdentityPolicy(TestData.Wrap(TestData.Options())));
    }

    [Fact]
    public void ApprovalFromAuthorizedResponderIsAccepted()
    {
        var published = Publish(TestData.ToolConfirmation());

        var result = Validate(published, Reply(published, "approve"));

        result.Outcome.ShouldBe(InteractionOutcome.Accepted);
        result.Answer.ShouldBe(new InteractionAnswer(InteractionDecisions.Approve, null));
    }

    [Fact]
    public void DenyIsAcceptedAsDenial()
    {
        var published = Publish(TestData.ToolConfirmation());

        Validate(published, Reply(published, "deny")).Answer!.Decision.ShouldBe(InteractionDecisions.Deny);
    }

    [Fact]
    public void AcceptedInputCarriesTypedAnswers()
    {
        var published = Publish(TestData.Input(TestData.Question("env", QuestionKind.SingleChoice)));

        var result = Validate(published, Reply(published, "accept", ""","env":"b" """));

        result.Outcome.ShouldBe(InteractionOutcome.Accepted);
        result.Answer!.Decision.ShouldBe(InteractionDecisions.Accept);
        result.Answer.Answers!.ToJsonString().ShouldBe("""{"env":{"state":"submitted","value":{"kind":"selected","value":"b"}}}""");
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("cancel")]
    public void DeclineAndCancelDoNotRequireAnswers(string decision)
    {
        var published = Publish(TestData.Input(TestData.Question("env", QuestionKind.SingleChoice)));

        var result = Validate(published, Reply(published, decision));

        result.Outcome.ShouldBe(InteractionOutcome.Accepted);
        result.Answer.ShouldBe(new InteractionAnswer(decision, null));
    }

    [Fact]
    public void OtherResponderIsForbidden()
    {
        var published = Publish(TestData.ToolConfirmation());

        Validate(published, Reply(published, "approve", objectId: "33333333-3333-3333-3333-333333333333")).Outcome.ShouldBe(InteractionOutcome.Forbidden);
        Validate(published, Reply(published, "approve", tenantId: "33333333-3333-3333-3333-333333333333")).Outcome.ShouldBe(InteractionOutcome.Forbidden);
        Validate(published, Reply(published, "approve", tenantId: null)).Outcome.ShouldBe(InteractionOutcome.Forbidden);
    }

    [Fact]
    public void ReplayIsDuplicate()
    {
        var published = Publish(TestData.ToolConfirmation());

        Validate(published, Reply(published, "approve")).Outcome.ShouldBe(InteractionOutcome.Accepted);
        Validate(published, Reply(published, "approve")).Outcome.ShouldBe(InteractionOutcome.Duplicate);
    }

    [Fact]
    public void ExpiredStaleAndGoneRequestsAreRejected()
    {
        var published = Publish(TestData.ToolConfirmation());
        var other = Publish(TestData.ToolConfirmation("tool-9"));

        Validate(published, Reply(other, "approve")).Outcome.ShouldBe(InteractionOutcome.StaleContext);
        Validate(published, Reply(published, "approve"), pending: false).Outcome.ShouldBe(InteractionOutcome.RuntimeRequestGone);

        _time.Advance(TimeSpan.FromMinutes(16));
        Validate(published, Reply(published, "approve")).Outcome.ShouldBe(InteractionOutcome.Expired);
    }

    [Fact]
    public void MissingTokenOrNonObjectDataIsInvalid()
    {
        var published = Publish(TestData.ToolConfirmation());
        using var text = JsonDocument.Parse("\"x\"");

        Validate(published, Reply(published, "approve") with { CorrelationToken = null }).Outcome.ShouldBe(InteractionOutcome.Invalid);
        Validate(published, Reply(published, "approve") with { Data = text.RootElement.Clone() }).Outcome.ShouldBe(InteractionOutcome.Invalid);
    }

    [Fact]
    public void UnknownDecisionOrInvalidAnswerIsInvalid()
    {
        var tool = Publish(TestData.ToolConfirmation());
        var input = Publish(TestData.Input(TestData.Question("env", QuestionKind.SingleChoice)));

        Validate(tool, Reply(tool, "accept")).Outcome.ShouldBe(InteractionOutcome.Invalid);
        Validate(input, Reply(input, "accept", ""","env":"z" """)).Outcome.ShouldBe(InteractionOutcome.Invalid);
        Validate(input, Reply(input, "approve")).Outcome.ShouldBe(InteractionOutcome.Invalid);
    }

    private (PendingInteraction Interaction, IssuedCorrelation Correlation) Publish(PendingInteraction interaction) =>
        (interaction, _tokens.Issue(interaction, TimeSpan.FromMinutes(15)));

    private ValidatedReply Validate((PendingInteraction Interaction, IssuedCorrelation Correlation) published, ChannelReply reply, bool pending = true) =>
        _validator.Validate(published.Interaction, published.Correlation, reply, () => pending);

    private static ChannelReply Reply(
        (PendingInteraction Interaction, IssuedCorrelation Correlation) published,
        string decision,
        string extra = "",
        string objectId = TestData.ObjectId,
        string? tenantId = TestData.TenantId)
    {
        using var data = JsonDocument.Parse($$$"""{"correlationToken":"{{{published.Correlation.Token}}}","decision":"{{{decision}}}"{{{extra}}}}""");
        return new ChannelReply(new ChannelIdentity("teams", objectId, tenantId), published.Correlation.Token, decision, data.RootElement.Clone());
    }
}
