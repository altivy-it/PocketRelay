using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Altivy.PocketRelay.Agents.AgentHost;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Interactions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.AgentHost;

[Trait("Category", "Unit")]
public sealed class AgentHostWorkerTest : IAsyncDisposable
{
    private const string Snapshot = """
        {"snapshot":{"resource":"ahp-chat:/chat-1","fromSeq":1,"state":{"activeTurn":{"id":"turn-1","responseParts":[
          {"kind":"toolCall","toolCall":{"status":"pending-confirmation","toolCallId":"tool-1","displayName":"Terminal","invocationMessage":"dotnet test"}}
        ]}}}}
        """;

    private readonly FakeConnection _connection = new();
    private readonly Mock<ISecretFileReader> _secrets = new();
    private readonly InteractionQueue _queue = new();
    private readonly AgentHostSession _session;

    public AgentHostWorkerTest()
    {
        _session = new AgentHostSession(TestData.Wrap(TestData.Options()), TimeProvider.System);
        _ = _secrets.Setup(reader => reader.ReadTextAsync("/secrets/agent-host.token", It.IsAny<CancellationToken>())).ReturnsAsync("token");
    }

    [Fact]
    public async Task SubscribesToConfiguredChatAndEnqueuesPendingRequestsWithOrigin()
    {
        using var worker = Worker();
        var run = worker.RunConnectionAsync(CancellationToken.None);

        var fromSnapshot = await ReadAsync();
        await _connection.PushAsync("""{"type":"chat/toolCallReady","turnId":"turn-1","toolCallId":"tool-1","invocationMessage":"dotnet test"}""");
        await _connection.PushAsync("""{"type":"chat/inputRequested","request":{"id":"req-1","message":"?"}}""");
        var fromNotification = await ReadAsync();
        _connection.Complete();
        await run;

        fromSnapshot.Key.ShouldBe("ToolConfirmation:tool-1");
        fromNotification.Key.ShouldBe("InputRequest:req-1");
        fromNotification.Origin.ShouldBe(new InteractionOrigin("vscode", "agent-host", "VS Code", TestData.ChatChannel));
        _queue.Reader.TryRead(out _).ShouldBeFalse();
        _connection.Endpoint!.ToString().ShouldBe("ws://127.0.0.1:40179/");
        _connection.Token.ShouldBe("token");
        _connection.Requests.Select(request => request.Method).ShouldBe(["initialize", "subscribe"]);
        _connection.Requests[0].Parameters["clientId"]!.GetValue<string>().ShouldBe(_session.ClientId);
        _connection.Requests[1].Parameters["channel"]!.GetValue<string>().ShouldBe(TestData.ChatChannel);
    }

    [Fact]
    public async Task ReconnectsAfterConnectionFailure()
    {
        var attempts = 0;
        var factory = new Mock<IAhpConnectionFactory>();
        _ = factory.Setup(item => item.Create()).Returns(() =>
        {
            _ = Interlocked.Increment(ref attempts);
            return new FakeConnection(failConnect: true);
        });
        using var worker = Worker(factory.Object);

        await worker.StartAsync(CancellationToken.None);
        await WaitUntil(() => Volatile.Read(ref attempts) >= 3);
        await worker.StopAsync(CancellationToken.None);

        attempts.ShouldBeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task DisabledAgentHostSourceNeverConnects()
    {
        var factory = new Mock<IAhpConnectionFactory>();
        using var worker = Worker(factory.Object, options => options.Sources =
        [
            new SourceOptions { Name = "vscode", Type = SourceTypes.AgentHost, Enabled = false },
        ]);

        await worker.StartAsync(CancellationToken.None);
        await worker.ExecuteTask!;

        factory.Verify(item => item.Create(), Times.Never);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private AgentHostWorker Worker(IAhpConnectionFactory? factory = null, Action<RelayOptions>? configure = null)
    {
        var options = TestData.Wrap(TestData.Options(configure));
        if (factory is null)
        {
            var mock = new Mock<IAhpConnectionFactory>();
            _ = mock.Setup(item => item.Create()).Returns(_connection);
            factory = mock.Object;
        }

        return new AgentHostWorker(
            factory,
            _session,
            new PendingInteractionTracker(options),
            _queue,
            _secrets.Object,
            TimeProvider.System,
            options,
            NullLogger<AgentHostWorker>.Instance);
    }

    private async Task<PendingInteraction> ReadAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await _queue.Reader.ReadAsync(timeout.Token);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class FakeConnection(bool failConnect = false) : IAhpConnection
    {
        private readonly Channel<AhpNotification> _notifications = Channel.CreateUnbounded<AhpNotification>();
        private long _serverSeq;

        public Uri? Endpoint { get; private set; }

        public string? Token { get; private set; }

        public List<(string Method, JsonObject Parameters)> Requests { get; } = [];

        public ChannelReader<AhpNotification> Notifications => _notifications.Reader;

        public Task ConnectAsync(Uri endpoint, string connectionToken, CancellationToken cancellationToken)
        {
            if (failConnect)
                throw new AhpConnectionClosedException();

            Endpoint = endpoint;
            Token = connectionToken;
            return Task.CompletedTask;
        }

        public Task<JsonElement> RequestAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
        {
            Requests.Add((method, parameters));
            return Task.FromResult(TestData.Json(method == "subscribe" ? Snapshot : """{"protocolVersion":"1.0.0"}"""));
        }

        public Task NotifyAsync(string method, JsonObject parameters, CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask PushAsync(string action) =>
            _notifications.Writer.WriteAsync(new AhpNotification("action", TestData.Json(
                $$"""{"channel":"{{TestData.ChatChannel}}","serverSeq":{{Interlocked.Increment(ref _serverSeq)}},"action":{{action}}}""")));

        public void Complete() => _notifications.Writer.Complete();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
