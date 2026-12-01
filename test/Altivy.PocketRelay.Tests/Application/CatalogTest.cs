using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Channels.Teams;
using Altivy.PocketRelay.Domain.Conversation;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Application;

[Trait("Category", "Unit")]
public sealed class CatalogTest
{
    [Fact]
    public void AgentCatalogFindsConnectorByNameAndCapability()
    {
        var source = new Mock<IInteractionSource>();
        _ = source.SetupGet(agent => agent.Name).Returns("vscode");
        var conversational = new Mock<IConversationalAgent>();
        _ = conversational.SetupGet(agent => agent.Name).Returns("claude");
        var catalog = new AgentCatalog([source.Object, conversational.Object]);

        catalog.All.Count.ShouldBe(2);
        catalog.TryGet<IInteractionSource>("vscode", out var found).ShouldBeTrue();
        found.ShouldBeSameAs(source.Object);
        catalog.TryGet<IConversationalAgent>("claude", out _).ShouldBeTrue();
        catalog.TryGet<IConversationalAgent>("vscode", out _).ShouldBeFalse();
        catalog.TryGet<IInteractionSource>("outro", out _).ShouldBeFalse();
    }

    [Fact]
    public void ChannelCatalogUsesFirstChannelAsDefault()
    {
        var teams = new Mock<IChannelConnector>();
        _ = teams.SetupGet(channel => channel.Name).Returns("teams");
        var other = new Mock<IChannelConnector>();
        _ = other.SetupGet(channel => channel.Name).Returns("telegram");
        var catalog = new ChannelCatalog([teams.Object, other.Object]);

        catalog.Default.ShouldBeSameAs(teams.Object);
        catalog.TryGet("telegram", out var found).ShouldBeTrue();
        found.ShouldBeSameAs(other.Object);
        catalog.TryGet("slack", out _).ShouldBeFalse();
        new ChannelCatalog([]).Default.ShouldBeNull();
    }

    [Fact]
    public async Task ConversationBusDeliversEventsInOrder()
    {
        var bus = new ConversationBus();
        var first = new AgentText("s1", DateTimeOffset.UnixEpoch, "um", Final: false);
        var second = new TurnCompleted("s1", DateTimeOffset.UnixEpoch, null, null);

        await bus.PublishAsync(first, CancellationToken.None);
        await bus.PublishAsync(second, CancellationToken.None);

        (await bus.Reader.ReadAsync()).ShouldBe(first);
        (await bus.Reader.ReadAsync()).ShouldBe(second);
    }

    [Fact]
    public void NoticeDescriptionsCoverInformativeEventsOnly()
    {
        var at = DateTimeOffset.UnixEpoch;

        AdaptiveCardBuilder.Describe(new AgentText("s", at, "texto", true)).ShouldBe(("Resposta do agente", "texto"));
        AdaptiveCardBuilder.Describe(new TurnCompleted("s", at, TimeSpan.FromSeconds(42), 0.12m)).Text
            .ShouldBe("O agente terminou o turno: 42 s · US$ 0.12.");
        AdaptiveCardBuilder.Footer(new TurnCompleted("s", at, TimeSpan.FromSeconds(42), 0.12m)).ShouldBeNull();

        // A resposta final vem junto com o fim do turno: uma mensagem so, com duracao e custo no rodape.
        var withText = new TurnCompleted("s", at, TimeSpan.FromSeconds(42), 0.12m, "feito");
        AdaptiveCardBuilder.Describe(withText).ShouldBe(("Resposta do agente", "feito"));
        AdaptiveCardBuilder.Footer(withText).ShouldBe("Turno concluído · 42 s · US$ 0.12");
        AdaptiveCardBuilder.Describe(new AgentError("s", at, "falhou")).Title.ShouldBe("Erro do agente");
        AdaptiveCardBuilder.Describe(new PermissionRequest("s", at, TestData.ToolConfirmation())).Title.ShouldBeNull();
        AdaptiveCardBuilder.Describe(new UserMessage("s", at, "oi", new("teams", "u"))).Title.ShouldBeNull();
    }
}
