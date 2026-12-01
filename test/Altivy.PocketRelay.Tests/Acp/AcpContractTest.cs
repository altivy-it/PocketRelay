using System.Text.Json.Nodes;
using Altivy.PocketRelay.Agents.Acp;
using Altivy.PocketRelay.Domain.Conversation;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Acp;

/// <summary>
/// Contrato do ACP com mensagens gravadas do Copilot CLI 1.0.110 (<c>copilot --acp</c>): permissão
/// recusada, permissão aprovada e retomada por <c>session/load</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AcpContractTest
{
    private const string SessionId = "0123456789abcdef0123456789abcdef";
    private readonly AcpTranslator _translator = new(SessionId, new ManualTimeProvider(DateTimeOffset.UnixEpoch));

    [Fact]
    public void RecordedHandshakeAndPermissionRequestHaveTheExpectedShape()
    {
        var lines = Fixture("permission-reject.jsonl");

        var initialize = lines[0]["result"]!;
        initialize["protocolVersion"]!.GetValue<int>().ShouldBe(AcpSession.ProtocolVersion);
        initialize["agentCapabilities"]!["loadSession"]!.GetValue<bool>().ShouldBeTrue();
        initialize["agentInfo"]!["title"]!.GetValue<string>().ShouldBe("Copilot");

        var permission = lines.Single(line => line["method"]?.GetValue<string>() == "session/request_permission");
        _ = permission["id"].ShouldNotBeNull();
        var toolCall = permission["params"]!["toolCall"]!;
        toolCall["title"]!.GetValue<string>().ShouldBe("Create file");
        toolCall["locations"]![0]!["path"]!.GetValue<string>().ShouldBe("/home/dev/projetos/exemplo/acp.txt");
        permission["params"]!["options"]!.AsArray().Select(option => option!["kind"]!.GetValue<string>())
            .ShouldBe(["allow_once", "allow_always", "reject_once"], ignoreOrder: true);
    }

    [Fact]
    public void ApprovedEditBecomesOneToolActivityAndFinalTextWithoutStatusLines()
    {
        var events = TranslateUpdates("permission-allow.jsonl");
        events.AddRange(_translator.Complete("end_turn", TimeSpan.FromSeconds(3)));

        var tool = events.OfType<ToolActivity>().ShouldHaveSingleItem();
        tool.Status.ShouldBe(ToolActivityStatus.Succeeded);
        tool.ToolName.ShouldStartWith("Creating /home/dev/projetos/exemplo/acp.txt");
        tool.Detail.ShouldContain("+++ depois\nok");
        events.OfType<AgentText>().ShouldBeEmpty();
        var turn = events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        turn.FinalText.ShouldBe("feito.");
        turn.Duration.ShouldBe(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void ToolRejectedInTheChannelIsNotRepeated()
    {
        var lines = Fixture("permission-reject.jsonl");
        var toolCallId = lines.Single(line => line["method"]?.GetValue<string>() == "session/request_permission")["params"]!["toolCall"]!["toolCallId"]!.GetValue<string>();
        _translator.RecordDecision(toolCallId, approved: false);

        var events = TranslateUpdates(lines);
        events.AddRange(_translator.Complete("end_turn", TimeSpan.Zero));

        events.OfType<ToolActivity>().ShouldBeEmpty();
        events.ShouldHaveSingleItem().ShouldBeOfType<TurnCompleted>().FinalText.ShouldBeNull();
    }

    [Fact]
    public void LoadReplaysHistoryBeforeTheNewAnswer()
    {
        var updates = Fixture("load-replay.jsonl")
            .Where(line => line["method"]?.GetValue<string>() == "session/update")
            .Select(line => line["params"]!["update"]!["sessionUpdate"]!.GetValue<string>())
            .ToList();

        updates.ShouldContain("user_message_chunk");
        updates.IndexOf("user_message_chunk").ShouldBeLessThan(updates.LastIndexOf("agent_message_chunk"));
    }

    [Theory]
    [InlineData("max_tokens", true)]
    [InlineData("refusal", true)]
    [InlineData("cancelled", false)]
    [InlineData("end_turn", false)]
    public void UnexpectedStopReasonBecomesError(string stopReason, bool error) =>
        _translator.Complete(stopReason, TimeSpan.Zero).OfType<AgentError>().Any().ShouldBe(error);

    [Fact]
    public void TextBeforeAToolIsItsOwnBlock()
    {
        var events = new List<ConversationEvent>();
        events.AddRange(_translator.Translate(Chunk("Vou criar ")));
        events.AddRange(_translator.Translate(Chunk("o arquivo.")));
        events.AddRange(_translator.Translate(JsonNode.Parse("""{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Run","rawInput":{"command":"ls"}}""")!.AsObject()));
        events.AddRange(_translator.Translate(JsonNode.Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"a.txt"}}]}""")!.AsObject()));
        events.AddRange(_translator.Complete("end_turn", TimeSpan.Zero));

        events[0].ShouldBe(new AgentText(SessionId, DateTimeOffset.UnixEpoch, "Vou criar o arquivo.", Final: false));
        events[1].ShouldBeOfType<ToolActivity>().Detail.ShouldBe("ls\n\n→ a.txt");
        events[2].ShouldBeOfType<TurnCompleted>().FinalText.ShouldBeNull();
    }

    private static JsonObject Chunk(string text) => new()
    {
        ["sessionUpdate"] = "agent_message_chunk",
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    private List<ConversationEvent> TranslateUpdates(string fixture) => TranslateUpdates(Fixture(fixture));

    private List<ConversationEvent> TranslateUpdates(List<JsonObject> lines) =>
    [
        .. lines
            .Where(line => line["method"]?.GetValue<string>() == "session/update")
            .SelectMany(line => _translator.Translate(line["params"]!["update"]!.AsObject())),
    ];

    private static List<JsonObject> Fixture(string name) =>
    [
        .. File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Acp", "Fixtures", name))
            .Where(line => line.Length > 0)
            .Select(line => JsonNode.Parse(line)!.AsObject()),
    ];
}
