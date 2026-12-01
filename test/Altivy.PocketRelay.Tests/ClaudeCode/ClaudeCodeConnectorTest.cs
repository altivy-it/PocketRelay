using Altivy.PocketRelay.Agents.ClaudeCode;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.ClaudeCode;

[Trait("Category", "Unit")]
public sealed class ClaudeCodeConnectorTest : IAsyncLifetime
{
    private const string CanUseTool = """
        {"type":"control_request","request_id":"perm-1","request":{"subtype":"can_use_tool","tool_name":"Bash","display_name":"Bash","input":{"command":"rm -rf build","description":"Limpa"},"description":"rm -rf build","tool_use_id":"toolu_1"}}
        """;

    private readonly FakeClaudeProcessFactory _processes = new();
    private readonly ConversationBus _bus = new();
    private readonly AgentSession _session = AgentSession.Create("claude", "/home/dev/projetos/exemplo", DateTimeOffset.UnixEpoch);
    private ClaudeCodeConnector _connector;

    public ClaudeCodeConnectorTest() => _connector = Create(TimeSpan.FromMinutes(15));

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _connector.DisposeAsync();

    [Fact]
    public async Task StartSendsInitializeFirstAndReturnsNewSessionId()
    {
        var agentSessionId = await StartAsync();

        Guid.TryParse(agentSessionId, out _).ShouldBeTrue();
        var launch = _processes.Launches.ShouldHaveSingleItem();
        launch.Executable.ShouldBe("claude");
        launch.Folder.ShouldBe(_session.Folder);
        launch.Arguments.ShouldContain("--session-id");
        launch.Arguments.ShouldContain(agentSessionId!);
        Process.Written[0]["request"]!["subtype"]!.GetValue<string>().ShouldBe("initialize");
        _connector.Capabilities.ShouldBe(AgentCapabilities.Approvals | AgentCapabilities.Conversation | AgentCapabilities.Notifications);
        _connector.Type.ShouldBe("claude-code");
    }

    [Fact]
    public async Task StartFailsWhenProcessExitsBeforeInitialize()
    {
        _processes.AnswerInitialize = false;
        var start = _connector.StartAsync(new StartSessionRequest(_session.Id, _session.Folder), CancellationToken.None);
        Process.Exit(1);

        (await Should.ThrowAsync<InvalidOperationException>(start)).Message.ShouldContain("código 1");
        _connector.RunningSessions.ShouldBe(0);
    }

    [Fact]
    public async Task ResumeUsesResumeFlagAndSameId()
    {
        var resumed = await _connector.StartAsync(new StartSessionRequest(_session.Id, _session.Folder, "conv-1"), CancellationToken.None);

        resumed.ShouldBe("conv-1");
        _processes.Launches[0].Arguments.ShouldContain("--resume");
        _processes.Launches[0].Arguments.ShouldContain("conv-1");
    }

    [Fact]
    public async Task UserMessageIsWrittenAndTranslatedEventsArePublished()
    {
        _ = await StartAsync();
        await _connector.SendAsync(_session, Message("ola"), CancellationToken.None);

        _ = await Process.NextWrittenAsync();
        var written = await Process.NextWrittenAsync();
        written.ToJsonString().ShouldBe("""{"type":"user","message":{"role":"user","content":"ola"}}""");

        Process.Emit("""{"type":"assistant","message":{"content":[{"type":"text","text":"oi"}]}}""");
        Process.Emit("""{"type":"result","subtype":"success","is_error":false,"result":"oi","duration_ms":10,"total_cost_usd":0.01}""");
        var turn = (await NextEventAsync()).ShouldBeOfType<TurnCompleted>();
        turn.FinalText.ShouldBe("oi");
        turn.CostUsd.ShouldBe(0.01m);
    }

    [Fact]
    public async Task PermissionRequestIsPublishedWithOriginAndApproveSendsOriginalInput()
    {
        var interaction = await RequestPermissionAsync();

        interaction.Kind.ShouldBe(InteractionKind.ToolConfirmation);
        interaction.Id.ShouldBe("perm-1");
        interaction.TurnId.ShouldBe("toolu_1");
        interaction.Title.ShouldBe("Claude Code quer usar Bash");
        interaction.Message.ShouldContain("command: rm -rf build");
        interaction.Origin.ShouldBe(new InteractionOrigin("claude", "claude-code", "Pocket Relay", _session.Id, _session.Folder));
        _connector.IsPending(interaction).ShouldBeTrue();

        (await _connector.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None))
            .ShouldBe(DispatchStatus.Accepted);

        (await Process.NextWrittenAsync()).ToJsonString().ShouldBe(
            """{"type":"control_response","response":{"subtype":"success","request_id":"perm-1","response":{"behavior":"allow","updatedInput":{"command":"rm -rf build","description":"Limpa"}}}}""");
        _connector.IsPending(interaction).ShouldBeFalse();
        (await NextEventAsync()).ShouldBeOfType<RelayNotice>().Text.ShouldBe("✅ Aprovado: Bash rm -rf build");
        (await _connector.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None))
            .ShouldBe(DispatchStatus.Unavailable);
    }

    [Fact]
    public async Task DenyAndUnknownDecisions()
    {
        var interaction = await RequestPermissionAsync();

        (await _connector.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Accept, []), CancellationToken.None))
            .ShouldBe(DispatchStatus.Rejected);
        _connector.IsPending(interaction).ShouldBeTrue();
        (await _connector.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Deny, null), CancellationToken.None))
            .ShouldBe(DispatchStatus.Accepted);

        var response = (await Process.NextWrittenAsync())["response"]!["response"]!;
        response["behavior"]!.GetValue<string>().ShouldBe("deny");
        response["message"]!.GetValue<string>().ShouldBe(StreamJson.DeniedMessage);
        (await NextEventAsync()).ShouldBeOfType<RelayNotice>().Text.ShouldBe("⛔ Recusado: Bash rm -rf build");

        // O resultado da ferramenta recusada nao vira outro aviso.
        Process.Emit("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"Recusado","is_error":true}]}}""");
        Process.Emit("""{"type":"result","subtype":"success","is_error":false,"result":"ok"}""");
        (await NextEventAsync()).ShouldBeOfType<TurnCompleted>().FinalText.ShouldBe("ok");
    }

    [Fact]
    public async Task UnansweredPermissionIsDeniedAfterTimeToLive()
    {
        await _connector.DisposeAsync();
        _connector = Create(TimeSpan.FromMilliseconds(50));
        var interaction = await RequestPermissionAsync();

        var response = (await Process.NextWrittenAsync())["response"]!["response"]!;
        response["behavior"]!.GetValue<string>().ShouldBe("deny");
        response["message"]!.GetValue<string>().ShouldBe(StreamJson.ExpiredMessage);
        _connector.IsPending(interaction).ShouldBeFalse();
        (await NextEventAsync()).ShouldBeOfType<RelayNotice>().Text.ShouldStartWith("⏱️ Sem resposta no prazo");
    }

    [Fact]
    public async Task CancelledRequestIsNoLongerPending()
    {
        var interaction = await RequestPermissionAsync();

        Process.Emit("""{"type":"control_cancel_request","request_id":"perm-1"}""");

        await WaitUntilAsync(() => !_connector.IsPending(interaction));
    }

    [Fact]
    public async Task UnsupportedControlRequestIsAnsweredWithError()
    {
        _ = await StartAsync();
        _ = await Process.NextWrittenAsync();

        Process.Emit("""{"type":"control_request","request_id":"hook-1","request":{"subtype":"hook_callback"}}""");

        var response = (await Process.NextWrittenAsync())["response"]!;
        response["subtype"]!.GetValue<string>().ShouldBe("error");
        response["request_id"]!.GetValue<string>().ShouldBe("hook-1");
    }

    [Fact]
    public async Task InterruptWritesControlRequest()
    {
        _ = await StartAsync();
        _ = await Process.NextWrittenAsync();

        await _connector.InterruptAsync(_session, CancellationToken.None);

        (await Process.NextWrittenAsync())["request"]!["subtype"]!.GetValue<string>().ShouldBe("interrupt");
    }

    [Fact]
    public async Task UnexpectedExitPublishesErrorAndFailedState()
    {
        var interaction = await RequestPermissionAsync();

        Process.Exit(2);

        (await NextEventAsync()).ShouldBeOfType<AgentError>().Message.ShouldContain("código 2");
        (await NextEventAsync()).ShouldBe(new SessionStateChanged(_session.Id, DateTimeOffset.UnixEpoch, SessionStatus.Failed, SessionOwner.Relay));
        await WaitUntilAsync(() => _connector.RunningSessions == 0);
        _connector.IsPending(interaction).ShouldBeFalse();
    }

    [Fact]
    public async Task StopClosesInputWithoutPublishingFailure()
    {
        _ = await StartAsync();

        await _connector.StopAsync(_session, CancellationToken.None);

        Process.InputClosed.ShouldBeTrue();
        Process.Killed.ShouldBeFalse();
        _connector.RunningSessions.ShouldBe(0);
        _bus.Reader.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task MessageToSessionWithoutProcessResumesIt()
    {
        var stored = _session with { AgentSessionId = "conv-9", Status = SessionStatus.Idle };

        await _connector.SendAsync(stored, Message("continua"), CancellationToken.None);

        _processes.Launches.ShouldHaveSingleItem().Arguments.ShouldContain("conv-9");
        _ = await Process.NextWrittenAsync();
        (await Process.NextWrittenAsync())["type"]!.GetValue<string>().ShouldBe("user");
    }

    [Fact]
    public async Task MessageToSessionWithoutIdFails() =>
        await Should.ThrowAsync<InvalidOperationException>(() => _connector.SendAsync(_session, Message("x"), CancellationToken.None));

    private FakeClaudeProcess Process => _processes.Processes[^1];

    private ClaudeCodeConnector Create(TimeSpan permissionTimeToLive) => new("claude", new ClaudeCodeRuntime(
        _processes,
        _bus,
        new ManualTimeProvider(DateTimeOffset.UnixEpoch),
        new ClaudeCodeOptions { StartTimeout = TimeSpan.FromSeconds(5) },
        permissionTimeToLive,
        NullLoggerFactory.Instance));

    private Task<string?> StartAsync() => _connector.StartAsync(new StartSessionRequest(_session.Id, _session.Folder), CancellationToken.None);

    private async Task<PendingInteraction> RequestPermissionAsync()
    {
        _ = await StartAsync();
        _ = await Process.NextWrittenAsync();
        Process.Emit(CanUseTool);
        return (await NextEventAsync()).ShouldBeOfType<PermissionRequest>().Interaction;
    }

    private UserMessage Message(string text) =>
        new(_session.Id, DateTimeOffset.UnixEpoch, text, new ChannelIdentity("teams", TestData.ObjectId, TestData.TenantId));

    private async Task<ConversationEvent> NextEventAsync() =>
        await _bus.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condicao não atingida.");

            await Task.Delay(10);
        }
    }
}
