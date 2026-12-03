using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Application.Routing;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Routing;

/// <summary>/chats, /conectar e /espelho com um agente que conduz conversas existentes (VS Code).</summary>
[Trait("Category", "Unit")]
public sealed class ConversationRouterChatsTest : IDisposable
{
    private const string ChatA = "ahp-chat:/aaaa1111-2222-3333-4444-555555555555";
    private const string ChatB = "ahp-chat:/aaab9999-2222-3333-4444-555555555555";
    private const string ChatOutside = "ahp-chat:/cccc1111-2222-3333-4444-555555555555";
    private static readonly ChannelIdentity s_owner = new("teams", TestData.ObjectId, TestData.TenantId);

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pocketrelay-chats-");
    private readonly DirectoryInfo _outside = Directory.CreateTempSubdirectory("pocketrelay-fora-");
    private readonly InMemorySessionStore _store = new();
    private readonly RecordingChannel _channel = new();
    private readonly Mock<IAttachableAgent> _vscode = new();
    private readonly Mock<IConversationalAgent> _claude = new();
    private ConversationRouter? _router;

    public ConversationRouterChatsTest()
    {
        var homolog = _root.CreateSubdirectory("relay-homolog").FullName;
        _ = _vscode.SetupGet(agent => agent.Name).Returns("vscode");
        _ = _vscode.SetupGet(agent => agent.Type).Returns("agent-host");
        _ = _vscode.Setup(agent => agent.ListConversationsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([
            new AgentConversation(ChatA, "Testes do Relay", homolog),
            new AgentConversation(ChatB, "Outro chat", homolog),
            new AgentConversation(ChatOutside, "Trabalho real", _outside.FullName),
            new AgentConversation("ahp-chat:/dddd1111", "Sem pasta", null),
        ]);
        _ = _vscode.Setup(agent => agent.StartAsync(It.IsAny<StartSessionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StartSessionRequest request, CancellationToken _) => request.Resume);
        _ = _claude.SetupGet(agent => agent.Name).Returns("claude");
        _ = _claude.SetupGet(agent => agent.Type).Returns("claude-code");
        _ = _claude.Setup(agent => agent.StartAsync(It.IsAny<StartSessionRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync("claude-1");
    }

    public void Dispose()
    {
        _router?.Dispose();
        _root.Delete(recursive: true);
        _outside.Delete(recursive: true);
    }

    [Fact]
    public async Task ChatsListsOnlyChatsInsideAllowedRoots()
    {
        await Router().HandleInputAsync(Input("/chats"), CancellationToken.None);

        var text = _channel.LastNotice;
        text.ShouldContain("- aaaa1111 Testes do Relay");
        text.ShouldContain("- aaab9999 Outro chat");
        text.ShouldNotContain("Trabalho real");
        text.ShouldNotContain("Sem pasta");
    }

    [Fact]
    public async Task AttachCreatesSessionBoundToChatWithMirrorOffByDefault()
    {
        await Router().HandleInputAsync(Input("/conectar aaaa1"), CancellationToken.None);

        var session = _store.Sessions.ShouldHaveSingleItem();
        session.Agent.ShouldBe("vscode");
        session.AgentSessionId.ShouldBe(ChatA);
        session.MirrorAll.ShouldBeFalse();
        session.Status.ShouldBe(SessionStatus.Idle);
        session.Folder.ShouldEndWith("relay-homolog");
        _vscode.Verify(agent => agent.StartAsync(new StartSessionRequest(session.Id, session.Folder, ChatA, false), It.IsAny<CancellationToken>()), Times.Once);
        _channel.LastNotice.ShouldContain("conectada ao chat 'Testes do Relay'");
        _channel.LastNotice.ShouldContain("Espelho: teams");
    }

    [Fact]
    public async Task AttachAcceptsMirrorAndAgentInAnyOrder()
    {
        await Router().HandleInputAsync(Input("/conectar aaaa1111 tudo vscode"), CancellationToken.None);

        var session = _store.Sessions.ShouldHaveSingleItem();
        session.MirrorAll.ShouldBeTrue();
        _vscode.Verify(agent => agent.StartAsync(It.Is<StartSessionRequest>(request => request.MirrorAll), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("/conectar aaa")]
    [InlineData("/conectar aaa1")]
    [InlineData("/conectar cccc1111")]
    [InlineData("/conectar dddd1111")]
    [InlineData("/conectar")]
    public async Task AttachRefusesShortAmbiguousOrOutsideChats(string text)
    {
        await Router().HandleInputAsync(Input(text), CancellationToken.None);

        _store.Sessions.ShouldBeEmpty();
        _vscode.Verify(agent => agent.StartAsync(It.IsAny<StartSessionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AttachingAgainReusesTheSessionAndUpdatesMirror()
    {
        var router = Router();
        await router.HandleInputAsync(Input("/conectar aaaa1111"), CancellationToken.None);
        await router.HandleInputAsync(Input("/conectar aaaa1111 tudo"), CancellationToken.None);

        var session = _store.Sessions.ShouldHaveSingleItem();
        session.MirrorAll.ShouldBeTrue();
        _vscode.Verify(agent => agent.StartAsync(It.IsAny<StartSessionRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        _vscode.Verify(agent => agent.SetMirror(It.Is<AgentSession>(item => item.Id == session.Id), true), Times.Once);
        _channel.LastNotice.ShouldContain("já conduz o chat");
    }

    [Fact]
    public async Task MirrorTogglesAndIsSavedAndAppliedToTheRunningChat()
    {
        var router = Router();
        await router.HandleInputAsync(Input("/conectar aaaa1111"), CancellationToken.None);

        await router.HandleInputAsync(Input("/espelho tudo"), CancellationToken.None);
        _store.Sessions.Single().MirrorAll.ShouldBeTrue();
        _channel.LastNotice.ShouldContain("Espelho: tudo");

        await router.HandleInputAsync(Input("/espelho teams"), CancellationToken.None);
        _store.Sessions.Single().MirrorAll.ShouldBeFalse();
        _vscode.Verify(agent => agent.SetMirror(It.IsAny<AgentSession>(), true), Times.Once);
        _vscode.Verify(agent => agent.SetMirror(It.IsAny<AgentSession>(), false), Times.Once);

        await router.HandleInputAsync(Input("/espelho"), CancellationToken.None);
        _channel.LastNotice.ShouldContain("Espelho: teams");
    }

    [Fact]
    public async Task MirrorRefusesSessionsThatAreNotAttached()
    {
        var router = Router();
        await router.HandleInputAsync(Input("/nova relay-homolog claude"), CancellationToken.None);

        await router.HandleInputAsync(Input("/espelho tudo"), CancellationToken.None);

        _store.Sessions.Single().MirrorAll.ShouldBeFalse();
        _channel.LastNotice.ShouldContain("/conectar");
    }

    [Fact]
    public async Task NewWithAttachableAgentPointsToAttach()
    {
        await Router().HandleInputAsync(Input("/nova relay-homolog vscode"), CancellationToken.None);

        _store.Sessions.ShouldBeEmpty();
        _channel.LastNotice.ShouldContain("/conectar");
    }

    [Fact]
    public async Task DefaultAgentForNewSkipsAttachableAgents()
    {
        await Router([_vscode.Object, _claude.Object]).HandleInputAsync(Input("/nova relay-homolog"), CancellationToken.None);

        _store.Sessions.ShouldHaveSingleItem().Agent.ShouldBe("claude");
    }

    [Fact]
    public async Task ChatsWithoutAttachableAgentExplains()
    {
        await Router([_claude.Object]).HandleInputAsync(Input("/chats"), CancellationToken.None);

        _channel.LastNotice.ShouldContain("Nenhum agente com conversas existentes");
    }

    [Fact]
    public async Task ChatsWithoutAgentListsEveryAttachableAgentAndExplainsEmptyOnes()
    {
        var terminal = Terminal(conversations: [], hint: "channels indisponível (organização): use /ausente.");

        await Router([_vscode.Object, terminal.Object, _claude.Object]).HandleInputAsync(Input("/chats"), CancellationToken.None);

        var text = _channel.LastNotice;
        text.ShouldContain("Chats de vscode");
        text.ShouldContain("channels indisponível (organização): use /ausente.");
    }

    [Fact]
    public async Task AttachFindsTheChatInAnyAttachableAgent()
    {
        var folder = _root.CreateSubdirectory("api").FullName;
        var terminal = Terminal(conversations: [new AgentConversation("7e071a93-aaaa-bbbb-cccc-dddddddddddd", "sessão do terminal em api", folder)]);

        await Router([_vscode.Object, terminal.Object]).HandleInputAsync(Input("/conectar 7e071a93"), CancellationToken.None);

        var session = _store.Sessions.ShouldHaveSingleItem();
        session.Agent.ShouldBe("terminal");
        session.Owner.ShouldBe(SessionOwner.Relay);
    }

    [Fact]
    public async Task UnavailableAgentMessageReachesTheChannel()
    {
        var folder = _root.CreateSubdirectory("api").FullName;
        var terminal = Terminal(conversations: [new AgentConversation("7e071a93-aaaa-bbbb-cccc-dddddddddddd", "sessão do terminal em api", folder)]);
        _ = terminal.Setup(agent => agent.StartAsync(It.IsAny<StartSessionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AgentUnavailableException("A sessão do terminal 7e071a93 não está aberta com o canal."));

        await Router([terminal.Object]).HandleInputAsync(Input("/conectar 7e071a93 terminal"), CancellationToken.None);

        _channel.LastNotice.ShouldBe("A sessão do terminal 7e071a93 não está aberta com o canal.");
        _store.Sessions.ShouldHaveSingleItem().Status.ShouldBe(SessionStatus.Failed);
    }

    [Fact]
    public async Task MessageRefusedByAgentIsExplainedAndSessionStaysIdle()
    {
        var folder = _root.CreateSubdirectory("api").FullName;
        var terminal = Terminal(conversations: [new AgentConversation("7e071a93-aaaa-bbbb-cccc-dddddddddddd", "sessão do terminal em api", folder)]);
        _ = terminal.Setup(agent => agent.SendAsync(It.IsAny<AgentSession>(), It.IsAny<Altivy.PocketRelay.Domain.Conversation.UserMessage>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AgentUnavailableException("A sessão do terminal fechou."));
        var router = Router([terminal.Object]);
        await router.HandleInputAsync(Input("/conectar 7e071a93"), CancellationToken.None);

        await router.HandleInputAsync(Input("rode os testes"), CancellationToken.None);

        _channel.LastNotice.ShouldBe("A sessão do terminal fechou.");
        _store.Sessions.ShouldHaveSingleItem().Status.ShouldBe(SessionStatus.Idle);
    }

    [Fact]
    public async Task StatusShowsHowTerminalSessionsTalk()
    {
        var terminal = Terminal(conversations: [], describe: "Sessões do terminal: fluxo atual, sem channels (organização).");

        await Router([_vscode.Object, terminal.Object]).HandleInputAsync(Input("/status"), CancellationToken.None);

        _channel.LastNotice.ShouldContain("Modo ausente: desligado.\nSessões do terminal: fluxo atual, sem channels (organização).");
    }

    private static Mock<IAttachableAgent> Terminal(AgentConversation[] conversations, string? hint = null, string? describe = null)
    {
        var terminal = new Mock<IAttachableAgent>();
        _ = terminal.SetupGet(agent => agent.Name).Returns("terminal");
        _ = terminal.SetupGet(agent => agent.Type).Returns("claude-hooks");
        _ = terminal.Setup(agent => agent.ListConversationsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(conversations);
        _ = terminal.Setup(agent => agent.EmptyListHintAsync(It.IsAny<CancellationToken>())).Returns(() => ValueTask.FromResult(hint));
        _ = terminal.Setup(agent => agent.DescribeAsync(It.IsAny<CancellationToken>())).Returns(() => ValueTask.FromResult(describe));
        _ = terminal.Setup(agent => agent.StartAsync(It.IsAny<StartSessionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StartSessionRequest request, CancellationToken _) => request.Resume);
        return terminal;
    }

    [Theory]
    [InlineData("teams", false)]
    [InlineData("TUDO", true)]
    [InlineData("all", true)]
    [InlineData("relay", false)]
    [InlineData("vscode", null)]
    public void ParsesMirrorWords(string value, bool? expected) =>
        ConversationRouter.ParseMirror(value).ShouldBe(expected);

    private ConversationRouter Router(IAgentConnector[]? agents = null) => _router ??= new(
        new ChannelInputQueue(),
        new ConversationBus(),
        new InteractionQueue(),
        _store,
        new AgentCatalog(agents ?? [_vscode.Object, _claude.Object]),
        new ChannelCatalog([_channel]),
        new IdentityRegistry(TestData.Wrap(TestData.Options()), new InMemoryIdentityStore()),
        new PairingService(new InMemoryChannelState(), new IdentityRegistry(TestData.Wrap(TestData.Options()), new InMemoryIdentityStore()), TimeProvider.System, TestData.Wrap(TestData.Options())),
        new PresenceState(new InMemoryChannelState()),
        TimeProvider.System,
        TestData.Wrap(TestData.Options(options => options.Sessions.AllowedRoots = [_root.FullName])),
        NullLogger<ConversationRouter>.Instance);

    private static ChannelInput Input(string text) => new("teams", "chat-1", s_owner, text, DateTimeOffset.UnixEpoch);
}
