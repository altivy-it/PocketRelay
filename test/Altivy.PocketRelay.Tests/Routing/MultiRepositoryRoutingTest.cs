using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Application.Routing;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Routing;

/// <summary>Vários repositórios na mesma conversa (S7-03): sessões acompanhadas e mensagens com <c>@repo</c>.</summary>
[Trait("Category", "Unit")]
public sealed class MultiRepositoryRoutingTest : IDisposable
{
    private static readonly ChannelIdentity s_owner = new("teams", TestData.ObjectId, TestData.TenantId);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pocketrelay-repos-");
    private readonly InMemorySessionStore _store = new();
    private readonly RecordingChannel _channel = new();
    private readonly Mock<IConversationalAgent> _agent = new();
    private readonly List<UserMessage> _received = [];
    private readonly ConversationRouter _router;

    public MultiRepositoryRoutingTest()
    {
        _ = _root.CreateSubdirectory("api");
        _ = _root.CreateSubdirectory("web");
        _ = _agent.SetupGet(agent => agent.Name).Returns("claude");
        _ = _agent.SetupGet(agent => agent.Type).Returns("claude-code");
        _ = _agent.Setup(agent => agent.StartAsync(It.IsAny<StartSessionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StartSessionRequest request, CancellationToken _) => request.Resume ?? $"conversa-{request.SessionId}");
        _ = _agent.Setup(agent => agent.SendAsync(It.IsAny<AgentSession>(), It.IsAny<UserMessage>(), It.IsAny<CancellationToken>()))
            .Callback<AgentSession, UserMessage, CancellationToken>((_, message, _) => _received.Add(message))
            .Returns(Task.CompletedTask);
        _router = CreateRouter(_store, _channel, _agent.Object, _root.FullName);
    }

    public void Dispose()
    {
        _router.Dispose();
        _root.Delete(recursive: true);
    }

    [Fact]
    public async Task PreviousSessionKeepsAnsweringAfterANewOneBecomesActive()
    {
        var (api, web) = await TwoRepositoriesAsync();
        _channel.Sent.Clear();

        await _router.HandleEventAsync(new AgentText(api.Id, DateTimeOffset.UnixEpoch, "testes da api ok", Final: true), CancellationToken.None);
        await _router.HandleEventAsync(new TurnCompleted(web.Id, DateTimeOffset.UnixEpoch, null, null), CancellationToken.None);

        _channel.Sent.Select(item => (item.Event.SessionId, item.Conversation)).ShouldBe([(api.Id, "chat-1"), (web.Id, "chat-1")]);
    }

    [Fact]
    public async Task AtRepositorySendsToThatSessionWithoutChangingTheActiveOne()
    {
        var (api, web) = await TwoRepositoriesAsync();

        await _router.HandleInputAsync(Input("@api rode os testes\ncom detalhe"), CancellationToken.None);
        await _router.HandleInputAsync(Input("@API e o lint"), CancellationToken.None);
        await _router.HandleInputAsync(Input($"@{web.ShortId} e o build"), CancellationToken.None);
        await _router.HandleInputAsync(Input("texto livre"), CancellationToken.None);

        _received.Select(message => (message.SessionId, message.Text)).ShouldBe(
        [
            (api.Id, "rode os testes\ncom detalhe"),
            (api.Id, "e o lint"),
            (web.Id, "e o build"),
            (web.Id, "texto livre"),
        ]);
        (await _store.GetBindingAsync("teams", "chat-1", CancellationToken.None))!.SessionId.ShouldBe(web.Id);
    }

    [Fact]
    public async Task UseAcceptsTheRepositoryName()
    {
        var (api, _) = await TwoRepositoriesAsync();

        await _router.HandleInputAsync(Input("/usar api"), CancellationToken.None);
        await _router.HandleInputAsync(Input("oi"), CancellationToken.None);

        _channel.LastNotice.ShouldContain($"{api.ShortId} api claude");
        _received.ShouldHaveSingleItem().SessionId.ShouldBe(api.Id);
        await _router.HandleInputAsync(Input("/sessoes"), CancellationToken.None);
        _channel.LastNotice.ShouldContain($"- [ativa] {api.ShortId} api");
        _channel.LastNotice.ShouldContain("- [acompanhada] ");
    }

    [Fact]
    public async Task DeleteStopsTheAgentAndRemovesTheSessionKeepingTheActiveOne()
    {
        var (api, web) = await TwoRepositoriesAsync();

        await _router.HandleInputAsync(Input("/excluir api"), CancellationToken.None);

        _agent.Verify(agent => agent.StopAsync(It.Is<AgentSession>(session => session.Id == api.Id), It.IsAny<CancellationToken>()), Times.Once);
        _channel.LastNotice.ShouldContain($"Sessão {api.ShortId} (api · claude) excluída");
        _channel.LastNotice.ShouldNotContain("sem sessão ativa");
        _store.Sessions.ShouldHaveSingleItem().Id.ShouldBe(web.Id);
        (await _store.GetFollowedAsync("teams", "chat-1", CancellationToken.None)).ShouldBe([web.Id]);
        (await _store.GetBindingAsync("teams", "chat-1", CancellationToken.None))!.SessionId.ShouldBe(web.Id);
    }

    [Fact]
    public async Task DeletingTheActiveSessionLeavesTheConversationWithoutOne()
    {
        var (_, web) = await TwoRepositoriesAsync();

        await _router.HandleInputAsync(Input($"/excluir {web.ShortId}"), CancellationToken.None);
        await _router.HandleInputAsync(Input("oi"), CancellationToken.None);

        (await _store.GetBindingAsync("teams", "chat-1", CancellationToken.None)).ShouldBeNull();
        _received.ShouldBeEmpty();
        _channel.Notices.ShouldContain(notice => notice.Contains("ficou sem sessão ativa"));
    }

    [Fact]
    public async Task UnknownOrAmbiguousTargetIsExplainedAndNothingIsSent()
    {
        _ = await TwoRepositoriesAsync();
        await _router.HandleInputAsync(Input("/nova web"), CancellationToken.None);

        await _router.HandleInputAsync(Input("@docs oi"), CancellationToken.None);
        _channel.LastNotice.ShouldContain("Sessão 'docs' não encontrada");

        await _router.HandleInputAsync(Input("@web oi"), CancellationToken.None);
        _channel.LastNotice.ShouldContain("Há 2 sessões em execução de 'web'");

        await _router.HandleInputAsync(Input("@api"), CancellationToken.None);
        _channel.LastNotice.ShouldContain("Uso: @api <mensagem>");
        _received.ShouldBeEmpty();
    }

    [Fact]
    public async Task DoubleAtSendsTheTextToTheActiveSession()
    {
        var (_, web) = await TwoRepositoriesAsync();

        await _router.HandleInputAsync(Input("@@api não é um alvo"), CancellationToken.None);

        _received.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            message => message.SessionId.ShouldBe(web.Id),
            message => message.Text.ShouldBe("@api não é um alvo"));
    }

    private async Task<(AgentSession Api, AgentSession Web)> TwoRepositoriesAsync()
    {
        await _router.HandleInputAsync(Input("/nova api"), CancellationToken.None);
        var api = _store.Sessions.Single();
        await _router.HandleInputAsync(Input("/nova web"), CancellationToken.None);
        var web = _store.Sessions.Single(session => session.Id != api.Id);
        return (api, web);
    }

    private static ConversationRouter CreateRouter(InMemorySessionStore store, RecordingChannel channel, IConversationalAgent agent, string root)
    {
        var registry = new IdentityRegistry(TestData.Wrap(TestData.Options()), new InMemoryIdentityStore());
        return new ConversationRouter(
            new ChannelInputQueue(),
            new ConversationBus(),
            new InteractionQueue(),
            store,
            new AgentCatalog([agent]),
            new ChannelCatalog([channel]),
            registry,
            new PairingService(new InMemoryChannelState(), registry, TimeProvider.System, TestData.Wrap(TestData.Options())),
            new PresenceState(new InMemoryChannelState()),
            TimeProvider.System,
            TestData.Wrap(TestData.Options(options => options.Sessions.AllowedRoots = [root])),
            NullLogger<ConversationRouter>.Instance);
    }

    private static ChannelInput Input(string text) => new("teams", "chat-1", s_owner, text, DateTimeOffset.UnixEpoch);
}
