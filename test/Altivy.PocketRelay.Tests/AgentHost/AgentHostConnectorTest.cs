using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Altivy.PocketRelay.Agents.AgentHost;
using Altivy.PocketRelay.Agents.AgentHost.Chats;
using Altivy.PocketRelay.Agents.AgentHost.Discovery;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.AgentHost;

[Trait("Category", "Unit")]
public sealed class AgentHostConnectorTest : IAsyncDisposable
{
    private const string Chat = "ahp-chat:/chat-2";
    private const string SessionId = "0123456789abcdef0123456789abcdef";
    private const string Pending = """
        {"snapshot":{"resource":"ahp-chat:/chat-2","state":{"activeTurn":{"id":"turn-vs","responseParts":[
          {"kind":"toolCall","toolCall":{"status":"pending-confirmation","toolCallId":"tool-1","displayName":"Terminal","invocationMessage":"dotnet test"}}
        ]}}}}
        """;

    private static readonly ChannelIdentity s_sender = new("teams", TestData.ObjectId, TestData.TenantId);

    private const string Idle = """{"snapshot":{"resource":"ahp-chat:/chat-2","state":{"turns":[]}}}""";

    private readonly ConversationBus _bus = new();
    private readonly HealthRegistry _health = new(TimeProvider.System);
    private readonly Mock<ISecretFileReader> _secrets = new();
    private readonly Mock<IChatDiscovery> _discovery = new();
    private readonly List<EchoConnection> _connections = [];
    private readonly RelayOptions _options = TestData.Options(options =>
    {
        options.AgentHost.ChatChannel = string.Empty;
        options.AgentHost.ReconnectDelay = TimeSpan.FromMilliseconds(20);
        options.AgentHost.EchoTimeout = TimeSpan.FromSeconds(2);
    });

    private string _snapshot = Idle;
    private AgentHostConnector? _connector;

    public AgentHostConnectorTest() =>
        _ = _secrets.Setup(reader => reader.ReadTextAsync("/secrets/agent-host.token", It.IsAny<CancellationToken>())).ReturnsAsync("token");

    public async ValueTask DisposeAsync()
    {
        if (_connector is not null)
            await _connector.DisposeAsync();
    }

    [Fact]
    public async Task StartSubscribesChatAndPublishesPendingApprovalWithSessionOrigin()
    {
        _snapshot = Pending;

        var started = await Connector().StartAsync(Request(), CancellationToken.None);

        started.ShouldBe(Chat);
        var connection = _connections.ShouldHaveSingleItem();
        connection.Requests.Select(request => request.Method).ShouldBe(["initialize", "subscribe"]);
        connection.Requests[1].Parameters["channel"]!.GetValue<string>().ShouldBe(Chat);
        var permission = (await NextAsync()).ShouldBeOfType<PermissionRequest>();
        permission.SessionId.ShouldBe(SessionId);
        permission.Interaction.Key.ShouldBe("ToolConfirmation:tool-1");
        permission.Interaction.Origin.ShouldBe(new InteractionOrigin("vscode", "agent-host", "VS Code", SessionId, "/home/usuario/projetos/relay-homolog"));
        Connector().IsPending(permission.Interaction).ShouldBeTrue();
    }

    [Fact]
    public async Task ApprovalIsDispatchedToTheChatAndAnnounced()
    {
        _snapshot = Pending;
        _ = await Connector().StartAsync(Request(), CancellationToken.None);
        var permission = (PermissionRequest)await NextAsync();

        var status = await Connector().ResolveAsync(permission.Interaction, new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None);

        status.ShouldBe(DispatchStatus.Accepted);
        var dispatched = _connections[0].Dispatched.ShouldHaveSingleItem();
        dispatched["channel"]!.GetValue<string>().ShouldBe(Chat);
        dispatched["action"]!["type"]!.GetValue<string>().ShouldBe("chat/toolCallConfirmed");
        dispatched["action"]!["approved"]!.GetValue<bool>().ShouldBeTrue();
        (await NextAsync()).ShouldBeOfType<RelayNotice>().Text.ShouldStartWith("✅ Aprovado");
    }

    [Fact]
    public async Task MessageStartsTurnAndRelayTurnIsTranslated()
    {
        var connector = Connector();
        _ = await connector.StartAsync(Request(), CancellationToken.None);

        await connector.SendAsync(Session(), new UserMessage(SessionId, DateTimeOffset.UnixEpoch, "rode os testes", s_sender), CancellationToken.None);

        var started = _connections[0].Dispatched.ShouldHaveSingleItem()["action"]!;
        started["type"]!.GetValue<string>().ShouldBe("chat/turnStarted");
        started["message"]!["text"]!.GetValue<string>().ShouldBe("rode os testes");
        var turnId = started["turnId"]!.GetValue<string>();
        await _connections[0].PushAsync($$$"""{"type":"chat/responsePart","turnId":"{{{turnId}}}","part":{"kind":"markdown","id":"p1","content":"Tudo certo."}}""");
        await _connections[0].PushAsync($$"""{"type":"chat/turnComplete","turnId":"{{turnId}}","duration":1200}""");
        (await NextAsync()).ShouldBeOfType<TurnCompleted>().FinalText.ShouldBe("Tudo certo.");
    }

    [Fact]
    public async Task MessageWhileChatIsBusyIsRefusedWithError()
    {
        _snapshot = Pending;
        var connector = Connector();
        _ = await connector.StartAsync(Request(), CancellationToken.None);
        _ = await NextAsync();
        await _connections[0].PushAsync("""{"type":"chat/turnStarted","turnId":"turn-vs","message":{"text":"no vscode"}}""");
        await WaitUntilAsync(() => _connections[0].Delivered >= 1);

        await connector.SendAsync(Session(), new UserMessage(SessionId, DateTimeOffset.UnixEpoch, "oi", s_sender), CancellationToken.None);

        _connections[0].Dispatched.ShouldBeEmpty();
        (await NextAsync()).ShouldBeOfType<AgentError>().Message.ShouldContain("meio de um turno");
    }

    [Fact]
    public async Task StopInterruptsActiveTurnWithTurnCancelled()
    {
        _snapshot = Pending;
        var connector = Connector();
        _ = await connector.StartAsync(Request(), CancellationToken.None);

        await connector.InterruptAsync(Session(), CancellationToken.None);

        var action = _connections[0].Dispatched.ShouldHaveSingleItem()["action"]!;
        action["type"]!.GetValue<string>().ShouldBe("chat/turnCancelled");
        action["turnId"]!.GetValue<string>().ShouldBe("turn-vs");
    }

    [Fact]
    public async Task ReconnectsAfterHostClosesTheConnection()
    {
        var connector = Connector();
        _ = await connector.StartAsync(Request(), CancellationToken.None);

        _connections[0].Complete();
        await WaitUntilAsync(() => _connections.Count == 2 && _connections[1].Requests.Count == 2);

        _connections[1].Requests[1].Parameters["channel"]!.GetValue<string>().ShouldBe(Chat);
        await WaitUntilAsync(() => _health.Snapshot() is [{ State: HealthState.Healthy }]);
        _health.Snapshot().ShouldHaveSingleItem().Name.ShouldBe($"agent-host:{SessionId[..8]}");
    }

    [Fact]
    public async Task MirrorCanBeChangedWhileRunning()
    {
        var connector = Connector();
        _ = await connector.StartAsync(Request(), CancellationToken.None);

        connector.SetMirror(Session(), mirrorAll: true);
        await _connections[0].PushAsync("""{"type":"chat/turnStarted","turnId":"turn-vs","message":{"text":"no vscode"}}""");

        (await NextAsync()).ShouldBeOfType<RelayNotice>().Text.ShouldBe("💬 Mensagem no VS Code: no vscode");
    }

    [Fact]
    public async Task StartWithoutChatOrWithFixedChatFails()
    {
        _options.AgentHost.ChatChannel = Chat;

        _ = await Should.ThrowAsync<InvalidOperationException>(() => Connector().StartAsync(new StartSessionRequest(SessionId, "/tmp"), CancellationToken.None));
        _ = await Should.ThrowAsync<InvalidOperationException>(() => Connector().StartAsync(Request(), CancellationToken.None));
        _connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task FirstConnectionFailureIsReported()
    {
        _failConnect = true;

        _ = await Should.ThrowAsync<AhpConnectionClosedException>(() => Connector().StartAsync(Request(), CancellationToken.None));
        Connector().ConnectedChats.ShouldBe(0);
    }

    [Fact]
    public async Task ListsConversationsWithFolderAndTitleFallback()
    {
        _ = _discovery.Setup(discovery => discovery.ListAsync(It.IsAny<AgentHostOptions>(), AgentHostConnector.ChatListSessionLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new DiscoveredChat("ahp-session:/s1", "Sessão A", "ahp-chat:/aaaa1111-0000", null, true, "/home/usuario/projetos/a"),
                new DiscoveredChat("ahp-session:/s2", "", "ahp-chat:/bbbb2222-0000", "Chat B", true, null),
            ]);

        var conversations = await Connector().ListConversationsAsync(CancellationToken.None);

        conversations.ShouldBe([
            new AgentConversation("ahp-chat:/aaaa1111-0000", "Sessão A", "/home/usuario/projetos/a"),
            new AgentConversation("ahp-chat:/bbbb2222-0000", "Chat B", null),
        ]);
        conversations[0].ShortId.ShouldBe("aaaa1111");
    }

    [Fact]
    public async Task RecoverReattachesOnlySessionsOwnedByRelay()
    {
        var connector = Connector();
        AgentSession[] sessions =
        [
            Session(),
            Session() with { Id = "1123456789abcdef0123456789abcdef", Owner = SessionOwner.Terminal },
            Session() with { Id = "2123456789abcdef0123456789abcdef", Status = SessionStatus.Stopped },
            Session() with { Id = "3123456789abcdef0123456789abcdef", Agent = "claude" },
        ];

        await connector.RecoverAsync(sessions, CancellationToken.None);

        connector.ConnectedChats.ShouldBe(1);
    }

    private bool _failConnect;

    private AgentHostConnector Connector() => _connector ??= new AgentHostConnector(
        new AgentHostSource(new AgentHostSession(TestData.Wrap(_options), TimeProvider.System), new PendingInteractionTracker(TestData.Wrap(_options))),
        _discovery.Object,
        new Factory(this),
        _secrets.Object,
        _bus,
        TimeProvider.System,
        TestData.Wrap(_options),
        NullLoggerFactory.Instance,
        _health);

    private static StartSessionRequest Request() => new(SessionId, "/home/usuario/projetos/relay-homolog", Chat);

    private static AgentSession Session() =>
        new(SessionId, "vscode", "/home/usuario/projetos/relay-homolog", SessionOwner.Relay, SessionStatus.Idle, Chat, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private async Task<ConversationEvent> NextAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await _bus.Reader.ReadAsync(timeout.Token);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class Factory(AgentHostConnectorTest test) : IAhpConnectionFactory
    {
        public IAhpConnection Create()
        {
            var connection = new EchoConnection(test._failConnect, test._snapshot);
            test._connections.Add(connection);
            return connection;
        }
    }

    /// <summary>Conexão falsa que ecoa as ações despachadas, como o Agent Host faz.</summary>
    private sealed class EchoConnection(bool failConnect, string snapshot) : IAhpConnection
    {
        private readonly Channel<AhpNotification> _notifications = Channel.CreateUnbounded<AhpNotification>();
        private string? _clientId;
        private long _serverSeq;
        private int _delivered;

        public List<(string Method, JsonObject Parameters)> Requests { get; } = [];

        public List<JsonObject> Dispatched { get; } = [];

        public int Delivered => Volatile.Read(ref _delivered);

        public ChannelReader<AhpNotification> Notifications => new CountingReader(_notifications.Reader, () => Interlocked.Increment(ref _delivered));

        public Task ConnectAsync(Uri endpoint, string connectionToken, CancellationToken cancellationToken) =>
            failConnect ? throw new AhpConnectionClosedException() : Task.CompletedTask;

        public Task<JsonElement> RequestAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
        {
            Requests.Add((method, parameters));
            if (method == "initialize")
                _clientId = parameters["clientId"]!.GetValue<string>();

            return Task.FromResult(TestData.Json(method == "subscribe" ? snapshot : """{"protocolVersion":"1.0.0"}"""));
        }

        public async Task NotifyAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
        {
            if (method != "dispatchAction")
                return;

            Dispatched.Add(parameters);
            var seq = parameters["clientSeq"]!.GetValue<long>();
            await _notifications.Writer.WriteAsync(new AhpNotification("action", TestData.Json(
                $$"""{"channel":"{{Chat}}","serverSeq":{{Interlocked.Increment(ref _serverSeq)}},"origin":{"clientId":"{{_clientId}}","clientSeq":{{seq}}},"action":{{parameters["action"]!.ToJsonString()}}}""")),
                cancellationToken);
        }

        public ValueTask PushAsync(string action) =>
            _notifications.Writer.WriteAsync(new AhpNotification("action", TestData.Json(
                $$"""{"channel":"{{Chat}}","serverSeq":{{Interlocked.Increment(ref _serverSeq)}},"action":{{action}}}""")));

        public void Complete() => _notifications.Writer.Complete();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingReader(ChannelReader<AhpNotification> inner, Action read) : ChannelReader<AhpNotification>
    {
        public override bool TryRead(out AhpNotification item)
        {
            if (!inner.TryRead(out item!))
                return false;

            read();
            return true;
        }

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) => inner.WaitToReadAsync(cancellationToken);

        public override Task Completion => inner.Completion;
    }
}
