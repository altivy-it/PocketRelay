using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Altivy.PocketRelay.Agents.Hooks;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Altivy.PocketRelay.Hook;
using Altivy.PocketRelay.Tests.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Hooks;

/// <summary>
/// <c>pocket-relay-hook channel</c> real contra o socket real do Relay: o MCP do lado do Claude Code é
/// simulado por filas de linhas (stdin/stdout do servidor de channel).
/// </summary>
[Trait("Category", "Integration")]
public sealed class ChannelSocketEndToEndTest : IAsyncLifetime, IDisposable
{
    private const string ClaudeSession = "7e071a93-1111-2222-3333-444444444444";
    private static readonly ChannelIdentity s_owner = new("teams", TestData.ObjectId, TestData.TenantId);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"prc-{Guid.NewGuid():N}"[..16]);
    private readonly ConversationBus _bus = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly LineQueueReader _claudeToServer = new();
    private readonly LineQueueWriter _serverToClaude = new();
    private TerminalHookSources _sources = null!;
    private HookSocketServer _server = null!;
    private ChannelServer _channel = null!;
    private Task<int> _channelRun = null!;

    private string SocketPath => Path.Combine(_folder, "hooks.sock");

    public async Task InitializeAsync()
    {
        var options = TestData.Options(relay =>
        {
            relay.Sources = [new SourceOptions { Name = "terminal", Type = SourceTypes.ClaudeHooks }];
            relay.Hooks.SocketPath = SocketPath;
        });
        _sources = new TerminalHookSources(
            new PresenceState(new InMemoryChannelState()), _bus, TimeProvider.System, TestData.Wrap(options), NullLoggerFactory.Instance, new FixedChannelSupport(true, "conta max"));
        _server = new HookSocketServer(_sources, NullLogger<HookSocketServer>.Instance);
        await _server.StartAsync(_stop.Token);
        while (!File.Exists(SocketPath))
            await Task.Delay(10);

        _channel = new ChannelServer(_claudeToServer, _serverToClaude, SocketPath, new ChannelLaunch(true, ClaudeSession, "/srv/projetos/api"), TimeSpan.FromMilliseconds(100));
        _channelRun = _channel.RunAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        _claudeToServer.Complete();
        _ = await _channelRun.WaitAsync(TimeSpan.FromSeconds(10));
        await _stop.CancelAsync();
        await _server.StopAsync(CancellationToken.None);
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    public void Dispose()
    {
        _channel.Dispose();
        _claudeToServer.Dispose();
        _serverToClaude.Dispose();
        _server.Dispose();
        _sources.Dispose();
        _stop.Dispose();
    }

    [Fact]
    public async Task ConversationAndApprovalRoundTripThroughTheSocket()
    {
        (await NextAsync()).ShouldBeOfType<TerminalNotice>().Text.ShouldContain("/conectar 7e071a93 terminal");
        var source = _sources.Source!;
        var session = AgentSession.Create("terminal", "/srv/projetos/api", DateTimeOffset.UnixEpoch) with { AgentSessionId = ClaudeSession };
        _ = await source.StartAsync(new StartSessionRequest(session.Id, session.Folder, ClaudeSession), CancellationToken.None);

        // Teams -> sessão do terminal.
        await source.SendAsync(session, new UserMessage(session.Id, DateTimeOffset.UnixEpoch, "qual a versão?", s_owner), CancellationToken.None);
        var notification = await _serverToClaude.NextAsync();
        notification["method"]!.GetValue<string>().ShouldBe("notifications/claude/channel");
        notification["params"]!["content"]!.GetValue<string>().ShouldBe("qual a versão?");
        notification["params"]!["meta"]!["chat_id"]!.GetValue<string>().ShouldBe(session.ShortId);

        // Resposta pela ferramenta reply -> Teams.
        _claudeToServer.Add($$$$"""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"reply","arguments":{"chat_id":"{{{{session.ShortId}}}}","text":"0.5.0"}}}""");
        (await _serverToClaude.NextAsync())["result"]!["content"]![0]!["text"]!.GetValue<string>().ShouldBe("sent");
        (await NextAsync()).ShouldBeOfType<AgentText>().Text.ShouldBe("0.5.0");

        // Pedido de permissão pelo channel -> cartão -> veredito de volta ao Claude Code.
        _claudeToServer.Add("""{"jsonrpc":"2.0","method":"notifications/claude/channel/permission_request","params":{"request_id":"qwert","tool_name":"Write","description":"Criar arquivo","input_preview":"{}"}}""");
        var interaction = (await NextAsync()).ShouldBeOfType<PermissionRequest>().Interaction;
        (await source.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None)).ShouldBe(DispatchStatus.Accepted);
        (await _serverToClaude.NextAsync())["params"]!.ToJsonString().ShouldBe("""{"request_id":"qwert","behavior":"allow"}""");

        // A sessão do terminal fecha -> o canal é avisado.
        _claudeToServer.Complete();
        (await NextAsync()).ShouldBeOfType<SessionStateChanged>().Owner.ShouldBe(SessionOwner.Terminal);
        _ = (await NextAsync()).ShouldBeOfType<AgentError>();
        source.OpenChannels.ShouldBeEmpty();
    }

    private async Task<ConversationEvent> NextAsync() =>
        await _bus.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>stdin do servidor de channel alimentado pelo teste.</summary>
    private sealed class LineQueueReader : TextReader
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        public void Add(string line) => _lines.Writer.TryWrite(line);

        public void Complete() => _lines.Writer.TryComplete();

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _lines.Reader.WaitToReadAsync(cancellationToken) && _lines.Reader.TryRead(out var line) ? line : null;
    }

    /// <summary>stdout do servidor de channel lido pelo teste.</summary>
    private sealed class LineQueueWriter : TextWriter
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        public override Encoding Encoding => Encoding.UTF8;

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            _ = _lines.Writer.TryWrite(buffer.ToString());
            return Task.CompletedTask;
        }

        public async Task<JsonObject> NextAsync() =>
            JsonNode.Parse(await _lines.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)))!.AsObject();
    }
}
