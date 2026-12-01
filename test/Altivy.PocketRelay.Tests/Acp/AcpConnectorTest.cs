using System.Text.Json.Nodes;
using Altivy.PocketRelay.Agents.Acp;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Acp;

[Trait("Category", "Unit")]
public sealed class AcpConnectorTest : IAsyncLifetime
{
    private readonly FakeAcpProcessFactory _processes = new();
    private readonly ConversationBus _bus = new();
    private readonly AgentSession _session = AgentSession.Create("copilot", "/home/dev/projetos/exemplo", DateTimeOffset.UnixEpoch);
    private AcpConnector _connector;

    public AcpConnectorTest() => _connector = Create(TimeSpan.FromMinutes(15));

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _connector.DisposeAsync();

    private FakeAcpProcess Process => _processes.Processes[^1];

    [Fact]
    public async Task StartNegotiatesAndCreatesSessionWithoutShell()
    {
        (await StartAsync()).ShouldBe("s-1");

        var launch = _processes.Launches.ShouldHaveSingleItem();
        launch.Executable.ShouldBe("copilot");
        launch.Arguments.ShouldBe(["--acp"]);
        launch.Folder.ShouldBe(_session.Folder);
        _connector.Type.ShouldBe("acp");
        _connector.Capabilities.ShouldBe(AgentCapabilities.Approvals | AgentCapabilities.Conversation | AgentCapabilities.Notifications);
        _connector.TerminalCommand(_session with { AgentSessionId = "s-1" }).ShouldBe("cd /home/dev/projetos/exemplo && copilot --resume s-1");
    }

    [Fact]
    public async Task PromptPublishesTextAndTurnWithFinalText()
    {
        _ = await StartAsync();
        await _connector.SendAsync(_session, Message("oi"), CancellationToken.None);

        var prompt = await Process.NextWrittenAsync();
        prompt["method"]!.GetValue<string>().ShouldBe("session/prompt");
        prompt["params"]!["prompt"]![0]!["text"]!.GetValue<string>().ShouldBe("oi");

        Process.Update(Chunk("Info: carregando"));
        Process.Update(Chunk("olá"));
        Process.Respond(Process.PromptId!.Value, new JsonObject { ["stopReason"] = "end_turn" });

        (await NextEventAsync()).ShouldBeOfType<TurnCompleted>().FinalText.ShouldBe("olá");
    }

    [Fact]
    public async Task PermissionApproveSelectsAllowOnceAndPublishesDecision()
    {
        var interaction = await RequestPermissionAsync();

        interaction.Title.ShouldBe("Copilot quer: Create file");
        interaction.Message.ShouldStartWith("/home/dev/projetos/exemplo/acp.txt");
        interaction.Origin.ShouldBe(new InteractionOrigin("copilot", "copilot", "Pocket Relay", _session.Id, _session.Folder));
        _connector.IsPending(interaction).ShouldBeTrue();

        (await _connector.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None))
            .ShouldBe(DispatchStatus.Accepted);

        var response = await Process.NextWrittenAsync();
        response["id"]!.GetValue<long>().ShouldBe(0);
        response["result"]!["outcome"]!.ToJsonString().ShouldBe("""{"outcome":"selected","optionId":"allow_once"}""");
        (await NextEventAsync()).ShouldBeOfType<RelayNotice>().Text.ShouldBe("✅ Aprovado: Create file /home/dev/projetos/exemplo/acp.txt");
        (await _connector.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None))
            .ShouldBe(DispatchStatus.Unavailable);
    }

    [Fact]
    public async Task PermissionDenySelectsRejectOnceAndHidesTheFailedTool()
    {
        var interaction = await RequestPermissionAsync();

        (await _connector.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Accept, []), CancellationToken.None))
            .ShouldBe(DispatchStatus.Rejected);
        (await _connector.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Deny, null), CancellationToken.None))
            .ShouldBe(DispatchStatus.Accepted);

        (await Process.NextWrittenAsync())["result"]!["outcome"]!["optionId"]!.GetValue<string>().ShouldBe("reject_once");
        (await NextEventAsync()).ShouldBeOfType<RelayNotice>().Text.ShouldStartWith("⛔ Recusado");

        Process.Update(JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"toolu_1","status":"failed"}""")!.AsObject());
        Process.Respond(Process.PromptId!.Value, new JsonObject { ["stopReason"] = "end_turn" });
        _ = (await NextEventAsync()).ShouldBeOfType<TurnCompleted>();
    }

    [Fact]
    public async Task UnansweredPermissionIsRejectedAfterTimeToLive()
    {
        await _connector.DisposeAsync();
        _connector = Create(TimeSpan.FromMilliseconds(50));
        var interaction = await RequestPermissionAsync();

        (await Process.NextWrittenAsync())["result"]!["outcome"]!["optionId"]!.GetValue<string>().ShouldBe("reject_once");
        (await NextEventAsync()).ShouldBeOfType<RelayNotice>().Text.ShouldStartWith("⏱️ Sem resposta no prazo");
        _connector.IsPending(interaction).ShouldBeFalse();
    }

    [Fact]
    public async Task InterruptCancelsPendingPermissionAndTurn()
    {
        var interaction = await RequestPermissionAsync();

        await _connector.InterruptAsync(_session, CancellationToken.None);

        (await Process.NextWrittenAsync())["result"]!["outcome"]!.ToJsonString().ShouldBe("""{"outcome":"cancelled"}""");
        var cancel = await Process.NextWrittenAsync();
        cancel["method"]!.GetValue<string>().ShouldBe("session/cancel");
        cancel["params"]!["sessionId"]!.GetValue<string>().ShouldBe("s-1");
        _connector.IsPending(interaction).ShouldBeFalse();
    }

    [Fact]
    public async Task ResumeLoadsSessionWithoutRepublishingHistory()
    {
        var resumed = await _connector.StartAsync(new StartSessionRequest(_session.Id, _session.Folder, "s-1"), CancellationToken.None);

        resumed.ShouldBe("s-1");
        Process.Methods.ShouldBe(["initialize", "session/load"]);
        await _connector.SendAsync(_session, Message("continua"), CancellationToken.None);
        _ = await Process.NextWrittenAsync();
        Process.Respond(Process.PromptId!.Value, new JsonObject { ["stopReason"] = "end_turn" });

        // O histórico repetido pelo session/load ("resposta antiga") não vira texto do novo turno.
        (await NextEventAsync()).ShouldBeOfType<TurnCompleted>().FinalText.ShouldBeNull();
    }

    [Fact]
    public async Task ResumeFailsWhenAgentCannotLoadSessions()
    {
        _processes.LoadSession = false;

        (await Should.ThrowAsync<InvalidOperationException>(
            () => _connector.StartAsync(new StartSessionRequest(_session.Id, _session.Folder, "s-1"), CancellationToken.None)))
            .Message.ShouldContain("loadSession");
        _connector.RunningSessions.ShouldBe(0);
    }

    [Fact]
    public async Task SecondPromptDuringTurnIsRefused()
    {
        _ = await StartAsync();
        await _connector.SendAsync(_session, Message("um"), CancellationToken.None);
        await _connector.SendAsync(_session, Message("dois"), CancellationToken.None);

        (await NextEventAsync()).ShouldBeOfType<AgentError>().Message.ShouldContain("turno anterior");
    }

    [Fact]
    public async Task UnsupportedAgentRequestGetsMethodNotFound()
    {
        _ = await StartAsync();
        Process.Emit("""{"jsonrpc":"2.0","id":7,"method":"fs/read_text_file","params":{"path":"/etc/passwd"}}""");

        var response = await NextWrittenOfAsync(message => message["id"]?.GetValue<long>() == 7);
        response["error"]!["code"]!.GetValue<int>().ShouldBe(-32601);
    }

    [Fact]
    public async Task UnexpectedExitPublishesErrorAndFailedState()
    {
        _ = await StartAsync();

        Process.Exit(3);

        (await NextEventAsync()).ShouldBeOfType<AgentError>().Message.ShouldContain("código 3");
        (await NextEventAsync()).ShouldBe(new SessionStateChanged(_session.Id, DateTimeOffset.UnixEpoch, SessionStatus.Failed, SessionOwner.Relay));
    }

    [Fact]
    public async Task StopClosesInputQuietly()
    {
        _ = await StartAsync();

        await _connector.StopAsync(_session, CancellationToken.None);

        Process.InputClosed.ShouldBeTrue();
        _connector.RunningSessions.ShouldBe(0);
        _bus.Reader.TryRead(out _).ShouldBeFalse();
    }

    private AcpConnector Create(TimeSpan permissionTimeToLive) => new("copilot", new SourceOptions { Name = "copilot", Type = "acp" }.CommandLine(), new AcpRuntime(
        _processes,
        _bus,
        new ManualTimeProvider(DateTimeOffset.UnixEpoch),
        new AcpOptions { StartTimeout = TimeSpan.FromSeconds(5) },
        permissionTimeToLive,
        NullLoggerFactory.Instance));

    private Task<string?> StartAsync() => _connector.StartAsync(new StartSessionRequest(_session.Id, _session.Folder), CancellationToken.None);

    private async Task<PendingInteraction> RequestPermissionAsync()
    {
        _ = await StartAsync();
        await _connector.SendAsync(_session, Message("crie acp.txt"), CancellationToken.None);
        _ = await NextWrittenOfAsync(message => message["method"]?.GetValue<string>() == "session/prompt");
        Process.Update(JsonNode.Parse("""{"sessionUpdate":"tool_call","toolCallId":"toolu_1","title":"Creating acp.txt","kind":"edit","status":"pending"}""")!.AsObject());
        Process.Emit("""
            {"jsonrpc":"2.0","id":0,"method":"session/request_permission","params":{"sessionId":"s-1","toolCall":{"toolCallId":"toolu_1","title":"Create file","kind":"edit","rawInput":{"fileName":"/home/dev/projetos/exemplo/acp.txt","diff":"+ok"},"locations":[{"path":"/home/dev/projetos/exemplo/acp.txt"}]},"options":[{"optionId":"allow_once","kind":"allow_once","name":"Allow once"},{"optionId":"reject_once","kind":"reject_once","name":"Reject"}]}}
            """);
        return (await NextEventAsync()).ShouldBeOfType<PermissionRequest>().Interaction;
    }

    private async Task<JsonObject> NextWrittenOfAsync(Func<JsonObject, bool> match)
    {
        while (true)
        {
            var message = await Process.NextWrittenAsync();
            if (match(message))
                return message;
        }
    }

    private static JsonObject Chunk(string text) => new()
    {
        ["sessionUpdate"] = "agent_message_chunk",
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    private UserMessage Message(string text) =>
        new(_session.Id, DateTimeOffset.UnixEpoch, text, new ChannelIdentity("teams", TestData.ObjectId, TestData.TenantId));

    private async Task<ConversationEvent> NextEventAsync() =>
        await _bus.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
}
