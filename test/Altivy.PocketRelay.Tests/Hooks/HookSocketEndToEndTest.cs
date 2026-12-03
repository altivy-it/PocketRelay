using System.Text;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Agents.Hooks;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Hook;
using Altivy.PocketRelay.Tests.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Hooks;

/// <summary>Cliente <c>pocket-relay-hook</c> contra o servidor real em um socket Unix temporário.</summary>
[Trait("Category", "Integration")]
public sealed class HookSocketEndToEndTest : IAsyncLifetime, IDisposable
{
    private const string PermissionPayload = """
        {"session_id":"502ea45b-8276-42d5-96b6-f8a184a2591d","cwd":"/srv/projetos/api","hook_event_name":"PermissionRequest",
         "tool_name":"Bash","tool_input":{"command":"npm test"},"permission_suggestions":[]}
        """;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"prh-{Guid.NewGuid():N}"[..16]);
    private readonly ConversationBus _bus = new();
    private readonly PresenceState _presence = new(new InMemoryChannelState());
    private readonly CancellationTokenSource _stop = new();
    private TerminalHookSources _sources = null!;
    private HookSocketServer _server = null!;

    private string SocketPath => Path.Combine(_folder, "hooks.sock");

    public async Task InitializeAsync()
    {
        var options = TestData.Options(relay =>
        {
            relay.Sources = [new SourceOptions { Name = "terminal", Type = SourceTypes.ClaudeHooks }];
            relay.Hooks.SocketPath = SocketPath;
        });
        _sources = new TerminalHookSources(_presence, _bus, TimeProvider.System, TestData.Wrap(options), NullLoggerFactory.Instance);
        _server = new HookSocketServer(_sources, NullLogger<HookSocketServer>.Instance);
        await _server.StartAsync(_stop.Token);
        await WaitUntilAsync(() => File.Exists(SocketPath));
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await _server.StopAsync(CancellationToken.None);
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    public void Dispose()
    {
        _server.Dispose();
        _sources.Dispose();
        _stop.Dispose();
    }

    [Fact]
    public void SocketAndFolderArePrivate()
    {
        if (OperatingSystem.IsWindows())
            return;

        File.GetUnixFileMode(_folder).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.GetUnixFileMode(SocketPath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task PresentModeAnswersAtOnceWithoutOutput()
    {
        var (code, output) = await RunClientAsync(PermissionPayload);

        code.ShouldBe(0);
        output.ShouldBeEmpty();
    }

    [Fact]
    public async Task AwayModeApprovalReachesClaudeCodeFormat()
    {
        await _presence.SetAwayAsync(true, CancellationToken.None);

        var client = RunClientAsync(PermissionPayload);
        var interaction = (await NextAsync()).ShouldBeOfType<PermissionRequest>().Interaction;
        _ = await _sources.Source!.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None);

        var (code, output) = await client.WaitAsync(TimeSpan.FromSeconds(10));
        code.ShouldBe(0);
        output.Trim().ShouldBe("""{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"}}}""");
    }

    [Fact]
    public async Task AwayModeDenialCarriesMessage()
    {
        await _presence.SetAwayAsync(true, CancellationToken.None);

        var client = RunClientAsync(PermissionPayload);
        var interaction = (await NextAsync()).ShouldBeOfType<PermissionRequest>().Interaction;
        _ = await _sources.Source!.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Deny, null), CancellationToken.None);

        var decision = JsonNode.Parse((await client.WaitAsync(TimeSpan.FromSeconds(10))).Output)!["hookSpecificOutput"]!["decision"]!;
        decision["behavior"]!.GetValue<string>().ShouldBe("deny");
        decision["message"]!.GetValue<string>().ShouldBe("Recusado pelo usuário no Pocket Relay.");
    }

    [Fact]
    public async Task StopNoticeIsDeliveredWithoutOutput()
    {
        await _presence.SetAwayAsync(true, CancellationToken.None);

        var (code, output) = await RunClientAsync("""{"session_id":"s-1","cwd":"/srv/x","hook_event_name":"Stop","last_assistant_message":"ok"}""");

        code.ShouldBe(0);
        output.ShouldBeEmpty();
        (await NextAsync()).ShouldBeOfType<TerminalNotice>().Text.ShouldStartWith("ok");
    }

    [Fact]
    public async Task WithoutRelayOrWithInvalidInputTheClientStaysSilent()
    {
        using var output = new StringWriter();
        (await HookClient.RunAsync(Input(PermissionPayload), output, Path.Combine(_folder, "nao-existe.sock"), CancellationToken.None))
            .ShouldBe(0);
        output.ToString().ShouldBeEmpty();
        (await RunClientAsync("isto nao e json")).ShouldBe((0, string.Empty));
        (await RunClientAsync("""{"sem":"evento"}""")).ShouldBe((0, string.Empty));
    }

    [Theory]
    [InlineData("""{"decision":"none"}""", null)]
    [InlineData("""{"decision":"talvez"}""", null)]
    [InlineData("""{"decision":"allow"}""", """{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"}}}""")]
    [InlineData("""{"decision":"deny"}""", """{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"deny","message":"Recusado no Pocket Relay."}}}""")]
    public void ClientTranslatesRelayDecision(string reply, string? expected) =>
        HookClient.Decision(reply).ShouldBe(expected);

    private async Task<(int Code, string Output)> RunClientAsync(string payload)
    {
        using var output = new StringWriter();
        var code = await HookClient.RunAsync(Input(payload), output, SocketPath, CancellationToken.None);
        return (code, output.ToString());
    }

    private static MemoryStream Input(string payload) => new(Encoding.UTF8.GetBytes(payload));

    private async Task<ConversationEvent> NextAsync() =>
        await _bus.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condicao nao atingida.");

            await Task.Delay(10);
        }
    }
}
