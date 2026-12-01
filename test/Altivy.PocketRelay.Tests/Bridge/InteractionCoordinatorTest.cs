using System.Text;
using System.Text.Json;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Interactions;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Bridge;

[Trait("Category", "Unit")]
public sealed class InteractionCoordinatorTest
{
    private readonly Mock<IInteractionSource> _source = new();
    private readonly Mock<IChannelConnector> _channel = new();
    private readonly CorrelationTokenService _tokens = new(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef"), TimeProvider.System);
    private Func<bool>? _channelPending;

    public InteractionCoordinatorTest()
    {
        _ = _source.SetupGet(source => source.Name).Returns(TestData.Origin.Source);
        _ = _source.Setup(source => source.IsPending(It.IsAny<PendingInteraction>())).Returns(true);
        _ = _channel.SetupGet(channel => channel.Name).Returns("teams");
        _ = _channel.SetupGet(channel => channel.Capabilities).Returns(ChannelCapabilities.Decisions | ChannelCapabilities.Notifications);
    }

    [Fact]
    public async Task ValidReplyIsResolvedInTheSameRequestOfTheSource()
    {
        InteractionAnswer? resolved = null;
        Reply(decision: InteractionDecisions.Approve);
        _ = _source.Setup(source => source.ResolveAsync(It.IsAny<PendingInteraction>(), It.IsAny<InteractionAnswer>(), It.IsAny<CancellationToken>()))
            .Callback<PendingInteraction, InteractionAnswer, CancellationToken>((_, answer, _) => resolved = answer)
            .ReturnsAsync(DispatchStatus.Accepted);

        var outcome = await Coordinator().ProcessAsync(TestData.ToolConfirmation(), CancellationToken.None);

        outcome.ShouldBe(InteractionOutcome.Accepted);
        resolved.ShouldBe(new InteractionAnswer(InteractionDecisions.Approve, null));
        _channelPending!().ShouldBeTrue();
    }

    [Theory]
    [InlineData("Rejected", "RuntimeRequestGone")]
    [InlineData("Unconfirmed", "Unconfirmed")]
    [InlineData("Unavailable", "Unconfirmed")]
    public async Task DispatchStatusMapsToOutcome(string dispatch, string expected)
    {
        Reply(decision: InteractionDecisions.Deny);
        _ = _source.Setup(source => source.ResolveAsync(It.IsAny<PendingInteraction>(), It.IsAny<InteractionAnswer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enum.Parse<DispatchStatus>(dispatch));

        (await Coordinator().ProcessAsync(TestData.ToolConfirmation(), CancellationToken.None)).ShouldBe(Enum.Parse<InteractionOutcome>(expected));
    }

    [Theory]
    [InlineData("DryRun")]
    [InlineData("Unsupported")]
    [InlineData("DeliveryUnavailable")]
    [InlineData("Expired")]
    [InlineData("RuntimeRequestGone")]
    public async Task ChannelFailureIsReturnedWithoutResolving(string failure)
    {
        _ = _channel.Setup(channel => channel.AskAsync(It.IsAny<PendingInteraction>(), It.IsAny<IssuedCorrelation>(), It.IsAny<Func<bool>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ChannelAskResult.Failed(Enum.Parse<InteractionOutcome>(failure)));

        (await Coordinator().ProcessAsync(TestData.ToolConfirmation(), CancellationToken.None)).ShouldBe(Enum.Parse<InteractionOutcome>(failure));
        VerifyNotResolved();
    }

    [Fact]
    public async Task ReplyFromAnotherUserIsForbidden()
    {
        Reply(decision: InteractionDecisions.Approve, objectId: "33333333-3333-3333-3333-333333333333");

        (await Coordinator().ProcessAsync(TestData.ToolConfirmation(), CancellationToken.None)).ShouldBe(InteractionOutcome.Forbidden);
        VerifyNotResolved();
    }

    [Fact]
    public async Task RequestFromUnknownSourceIsNotAsked()
    {
        var foreign = TestData.ToolConfirmation() with { Origin = TestData.Origin with { Source = "desconhecida" } };

        (await Coordinator().ProcessAsync(foreign, CancellationToken.None)).ShouldBe(InteractionOutcome.Unsupported);
        VerifyNotAsked();
    }

    [Fact]
    public async Task AgentWithoutInteractionCapabilityIsNotAsked()
    {
        var notifier = new Mock<IAgentConnector>();
        _ = notifier.SetupGet(agent => agent.Name).Returns("avisos");
        var interaction = TestData.ToolConfirmation() with { Origin = TestData.Origin with { Source = "avisos" } };

        (await Coordinator(notifier.Object).ProcessAsync(interaction, CancellationToken.None)).ShouldBe(InteractionOutcome.Unsupported);
        VerifyNotAsked();
    }

    [Fact]
    public async Task ChannelWithoutDecisionsIsNotAsked()
    {
        _ = _channel.SetupGet(channel => channel.Capabilities).Returns(ChannelCapabilities.Notifications);

        (await Coordinator().ProcessAsync(TestData.ToolConfirmation(), CancellationToken.None)).ShouldBe(InteractionOutcome.Unsupported);
        VerifyNotAsked();
    }

    [Fact]
    public void FingerprintDoesNotExposeKey()
    {
        var fingerprint = InteractionCoordinator.Fingerprint("ToolConfirmation:tool-1");

        fingerprint.Length.ShouldBe(12);
        fingerprint.ShouldNotContain("tool");
    }

    private InteractionCoordinator Coordinator(params IAgentConnector[] extra)
    {
        var options = TestData.Wrap(TestData.Options());
        return new InteractionCoordinator(
            _tokens,
            new ReplyValidator(_tokens, new ResponderIdentityPolicy(options)),
            new AgentCatalog([_source.Object, .. extra]),
            new ChannelCatalog([_channel.Object]),
            options,
            NullLogger<InteractionCoordinator>.Instance);
    }

    // O canal "responde" com o token que recebeu, como o botao do cartao faria.
    private void Reply(string decision, string objectId = TestData.ObjectId) =>
        _ = _channel.Setup(channel => channel.AskAsync(It.IsAny<PendingInteraction>(), It.IsAny<IssuedCorrelation>(), It.IsAny<Func<bool>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PendingInteraction _, IssuedCorrelation correlation, Func<bool> pending, CancellationToken _) =>
            {
                _channelPending = pending;
                using var data = JsonDocument.Parse("{}");
                return ChannelAskResult.Answered(new ChannelReply(
                    new ChannelIdentity("teams", objectId, TestData.TenantId), correlation.Token, decision, data.RootElement.Clone()));
            });

    private void VerifyNotResolved() =>
        _source.Verify(
            source => source.ResolveAsync(It.IsAny<PendingInteraction>(), It.IsAny<InteractionAnswer>(), It.IsAny<CancellationToken>()),
            Times.Never);

    private void VerifyNotAsked() =>
        _channel.Verify(
            channel => channel.AskAsync(It.IsAny<PendingInteraction>(), It.IsAny<IssuedCorrelation>(), It.IsAny<Func<bool>>(), It.IsAny<CancellationToken>()),
            Times.Never);
}
