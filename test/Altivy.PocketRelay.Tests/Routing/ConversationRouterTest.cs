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

[Trait("Category", "Unit")]
public sealed class ConversationRouterTest : IDisposable
{
    private static readonly ChannelIdentity s_owner = new("teams", TestData.ObjectId, TestData.TenantId);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pocketrelay-root-");
    private readonly InMemorySessionStore _store = new();
    private readonly RecordingChannel _channel = new();
    private readonly InteractionQueue _interactions = new();
    private readonly Mock<IConversationalAgent> _agent = new();
    private readonly List<UserMessage> _received = [];

    public ConversationRouterTest()
    {
        _ = _root.CreateSubdirectory("api");
        _ = _root.CreateSubdirectory("meu projeto");
        _ = _agent.SetupGet(agent => agent.Name).Returns("claude");
        _ = _agent.SetupGet(agent => agent.Type).Returns("claude-code");
        _ = _agent.Setup(agent => agent.TerminalCommand(It.IsAny<AgentSession>()))
            .Returns<AgentSession>(session => $"cl -d {session.Folder} -r {session.AgentSessionId}");
        _ = _agent.Setup(agent => agent.StartAsync(It.IsAny<StartSessionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StartSessionRequest request, CancellationToken _) => request.Resume ?? "claude-conversa-1");
        _ = _agent.Setup(agent => agent.SendAsync(It.IsAny<AgentSession>(), It.IsAny<UserMessage>(), It.IsAny<CancellationToken>()))
            .Callback<AgentSession, UserMessage, CancellationToken>((_, message, _) => _received.Add(message))
            .Returns(Task.CompletedTask);
    }

    private ConversationRouter? _router;
    private IdentityRegistry? _registry;
    private PairingService? _pairing;

    public void Dispose()
    {
        _router?.Dispose();
        _root.Delete(recursive: true);
    }

    [Fact]
    public async Task UnauthorizedSenderIsIgnoredSilently()
    {
        await Router().HandleInputAsync(Input("/nova api", sender: s_owner with { UserId = "33333333-3333-3333-3333-333333333333" }), CancellationToken.None);

        _channel.Sent.ShouldBeEmpty();
        _store.Sessions.ShouldBeEmpty();
    }

    [Fact]
    public async Task MessageWithoutActiveSessionGetsHint()
    {
        await Router().HandleInputAsync(Input("rode os testes"), CancellationToken.None);

        _channel.LastNotice.ShouldContain("Nenhuma sessão ativa");
        _received.ShouldBeEmpty();
    }

    [Fact]
    public async Task NewSessionStartsAgentBindsConversationAndForwardsMessages()
    {
        var router = Router();

        await router.HandleInputAsync(Input("/nova api"), CancellationToken.None);
        await router.HandleInputAsync(Input("rode os testes\n\tcom detalhe"), CancellationToken.None);

        var session = _store.Sessions.ShouldHaveSingleItem();
        session.Folder.ShouldBe(Path.Combine(_root.FullName, "api"));
        session.Agent.ShouldBe("claude");
        session.AgentSessionId.ShouldBe("claude-conversa-1");
        session.Owner.ShouldBe(SessionOwner.Relay);
        session.Status.ShouldBe(SessionStatus.Busy);
        _channel.Notices.First().ShouldContain(session.ShortId);
        var message = _received.ShouldHaveSingleItem();
        message.Text.ShouldBe("rode os testes\n\tcom detalhe");
        message.SessionId.ShouldBe(session.Id);
        message.Sender.ShouldBe(s_owner);
        _agent.Verify(agent => agent.StartAsync(new StartSessionRequest(session.Id, session.Folder, null), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("/nova \"meu projeto\"", "meu projeto")]
    [InlineData("/nova api", "api")]
    public async Task RelativeFolderResolvesUnderFirstRoot(string text, string folder)
    {
        await Router().HandleInputAsync(Input(text), CancellationToken.None);

        _store.Sessions.ShouldHaveSingleItem().Folder.ShouldBe(Path.Combine(_root.FullName, folder));
    }

    [Theory]
    [InlineData("/nova /etc")]
    [InlineData("/nova ../fora")]
    [InlineData("/nova inexistente")]
    [InlineData("/nova")]
    public async Task FolderOutsideRootsOrMissingIsRefused(string text)
    {
        await Router().HandleInputAsync(Input(text), CancellationToken.None);

        _store.Sessions.ShouldBeEmpty();
        _agent.Verify(agent => agent.StartAsync(It.IsAny<StartSessionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _channel.Sent.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task LinkInsideRootPointingOutsideIsRefused()
    {
        var outside = Directory.CreateTempSubdirectory("pocketrelay-fora-");
        try
        {
            _ = Directory.CreateSymbolicLink(Path.Combine(_root.FullName, "atalho"), outside.FullName);

            await Router().HandleInputAsync(Input("/nova atalho"), CancellationToken.None);

            _store.Sessions.ShouldBeEmpty();
            _channel.LastNotice.ShouldContain("fora das pastas permitidas");
        }
        finally
        {
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RootReachedThroughLinkUsesTheRealFolder()
    {
        var parent = Directory.CreateTempSubdirectory("pocketrelay-link-");
        try
        {
            var link = Path.Combine(parent.FullName, "home");
            _ = Directory.CreateSymbolicLink(link, _root.FullName);
            using var router = Create(root: link);

            await router.HandleInputAsync(Input($"/nova {Path.Combine(link, "api")}"), CancellationToken.None);

            _store.Sessions.ShouldHaveSingleItem().Folder.ShouldBe(Path.Combine(ConversationRouter.RealPath(_root.FullName), "api"));
            ConversationRouter.RealPath(Path.Combine(link, "api")).ShouldBe(Path.Combine(ConversationRouter.RealPath(_root.FullName), "api"));
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WithoutConversationalAgentNewIsRefused()
    {
        using var router = Create(agents: []);
        await router.HandleInputAsync(Input("/nova api"), CancellationToken.None);

        _channel.LastNotice.ShouldContain("Nenhum agente conversacional");
        _store.Sessions.ShouldBeEmpty();
    }

    [Fact]
    public async Task AgentStartFailureMarksSessionFailed()
    {
        _ = _agent.Setup(agent => agent.StartAsync(It.IsAny<StartSessionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("sem binario"));

        await Router().HandleInputAsync(Input("/nova api"), CancellationToken.None);

        _store.Sessions.ShouldHaveSingleItem().Status.ShouldBe(SessionStatus.Failed);
        _channel.LastNotice.ShouldContain("Falha ao iniciar claude");
    }

    [Fact]
    public async Task SessionsListMarksActiveAndUseSwitchesIt()
    {
        var router = Router();
        await router.HandleInputAsync(Input("/nova api"), CancellationToken.None);
        await router.HandleInputAsync(Input("/nova \"meu projeto\""), CancellationToken.None);
        var first = _store.Sessions.Single(session => session.Folder.EndsWith("api", StringComparison.Ordinal));

        await router.HandleInputAsync(Input($"/usar {first.ShortId}"), CancellationToken.None);
        await router.HandleInputAsync(Input("/sessoes"), CancellationToken.None);

        _channel.LastNotice.Split('\n').Single(line => line.StartsWith('*')).ShouldContain(first.ShortId);
    }

    [Fact]
    public async Task UseWithUnknownIdIsReported()
    {
        await Router().HandleInputAsync(Input("/usar ffffffff"), CancellationToken.None);

        _channel.LastNotice.ShouldContain("não encontrada");
    }

    [Fact]
    public async Task TerminalHandOffStopsAgentAndResumeBringsItBack()
    {
        var router = Router();
        await router.HandleInputAsync(Input("/nova api"), CancellationToken.None);

        await router.HandleInputAsync(Input("/terminal"), CancellationToken.None);
        var handedOff = _store.Sessions.Single();
        handedOff.Owner.ShouldBe(SessionOwner.Terminal);
        handedOff.Status.ShouldBe(SessionStatus.Stopped);
        _channel.LastNotice.ShouldContain($"cl -d {Path.Combine(_root.FullName, "api")} -r claude-conversa-1");

        await router.HandleInputAsync(Input("continua"), CancellationToken.None);
        _channel.LastNotice.ShouldContain("está com o terminal");
        _received.ShouldBeEmpty();

        await router.HandleInputAsync(Input("/retomar"), CancellationToken.None);
        var resumed = _store.Sessions.Single();
        resumed.Owner.ShouldBe(SessionOwner.Relay);
        resumed.Status.ShouldBe(SessionStatus.Idle);
        _agent.Verify(agent => agent.StopAsync(It.IsAny<AgentSession>(), It.IsAny<CancellationToken>()), Times.Once);
        _agent.Verify(agent => agent.StartAsync(new StartSessionRequest(resumed.Id, resumed.Folder, "claude-conversa-1"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StopInterruptsAndEndStopsSession()
    {
        var router = Router();
        await router.HandleInputAsync(Input("/nova api"), CancellationToken.None);

        await router.HandleInputAsync(Input("/parar"), CancellationToken.None);
        await router.HandleInputAsync(Input("/encerrar"), CancellationToken.None);
        await router.HandleInputAsync(Input("mais uma"), CancellationToken.None);

        _agent.Verify(agent => agent.InterruptAsync(It.IsAny<AgentSession>(), It.IsAny<CancellationToken>()), Times.Once);
        _agent.Verify(agent => agent.StopAsync(It.IsAny<AgentSession>(), It.IsAny<CancellationToken>()), Times.Once);
        _store.Sessions.Single().Status.ShouldBe(SessionStatus.Stopped);
        _channel.LastNotice.ShouldContain("está encerrada");
    }

    [Fact]
    public async Task EscapedSlashIsForwardedAndUnknownCommandGetsHelp()
    {
        var router = Router();
        await router.HandleInputAsync(Input("/nova api"), CancellationToken.None);

        await router.HandleInputAsync(Input("//home/x/arquivo.txt"), CancellationToken.None);
        await router.HandleInputAsync(Input("/xyz"), CancellationToken.None);

        _received.ShouldHaveSingleItem().Text.ShouldBe("/home/x/arquivo.txt");
        _channel.LastNotice.ShouldContain("Comando desconhecido");
    }

    [Fact]
    public async Task PermissionAndQuestionEventsGoToTheApprovalQueue()
    {
        var router = Router();

        await router.HandleEventAsync(new PermissionRequest("s1", DateTimeOffset.UnixEpoch, TestData.ToolConfirmation()), CancellationToken.None);
        await router.HandleEventAsync(new Question("s1", DateTimeOffset.UnixEpoch, TestData.Input()), CancellationToken.None);

        _interactions.Reader.TryRead(out var first).ShouldBeTrue();
        first!.Key.ShouldBe("ToolConfirmation:tool-1");
        _interactions.Reader.TryRead(out var second).ShouldBeTrue();
        second!.Key.ShouldBe("InputRequest:req-1");
        _channel.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task InformativeEventsAreDeliveredToBoundConversationsAndUpdateSession()
    {
        var router = Router();
        await router.HandleInputAsync(Input("/nova api"), CancellationToken.None);
        await router.HandleInputAsync(Input("rode"), CancellationToken.None);
        var session = _store.Sessions.Single();
        _channel.Sent.Clear();

        await router.HandleEventAsync(new AgentText(session.Id, DateTimeOffset.UnixEpoch, "Pronto.", Final: true), CancellationToken.None);
        await router.HandleEventAsync(new TurnCompleted(session.Id, DateTimeOffset.UnixEpoch, null, null), CancellationToken.None);
        await router.HandleEventAsync(new AgentText("outra-sessão", DateTimeOffset.UnixEpoch, "não", Final: true), CancellationToken.None);

        _channel.Sent.Select(item => (item.Event.GetType().Name, item.Conversation)).ShouldBe([("AgentText", "chat-1"), ("TurnCompleted", "chat-1")]);
        _store.Sessions.Single().Status.ShouldBe(SessionStatus.Idle);
    }

    [Fact]
    public async Task SessionStateEventUpdatesOwnerAndStatus()
    {
        var router = Router();
        await router.HandleInputAsync(Input("/nova api"), CancellationToken.None);
        var session = _store.Sessions.Single();

        await router.HandleEventAsync(new SessionStateChanged(session.Id, DateTimeOffset.UnixEpoch, SessionStatus.Stopped, SessionOwner.Terminal), CancellationToken.None);

        _store.Sessions.Single().Owner.ShouldBe(SessionOwner.Terminal);
        _store.Sessions.Single().Status.ShouldBe(SessionStatus.Stopped);
    }

    private PresenceState Presence { get; } = new(new InMemoryChannelState());

    private IdentityRegistry Registry => _registry ??= new IdentityRegistry(TestData.Wrap(TestData.Options()), new InMemoryIdentityStore());

    private PairingService Pairing => _pairing ??= new PairingService(new InMemoryChannelState(), Registry, TimeProvider.System, TestData.Wrap(TestData.Options()));

    private ConversationRouter Router() => _router ??= Create();

    private ConversationRouter Create(IAgentConnector[]? agents = null, string? root = null) =>
        new(
            new ChannelInputQueue(),
            new ConversationBus(),
            _interactions,
            _store,
            new AgentCatalog(agents ?? [_agent.Object]),
            new ChannelCatalog([_channel]),
            Registry,
            Pairing,
            Presence,
            TimeProvider.System,
            TestData.Wrap(TestData.Options(options => options.Sessions.AllowedRoots = [root ?? _root.FullName])),
            NullLogger<ConversationRouter>.Instance);

    private static ChannelInput Input(string text, ChannelIdentity? sender = null) =>
        new("teams", "chat-1", sender ?? s_owner, text, DateTimeOffset.UnixEpoch);
}
