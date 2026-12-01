using System.Text.Json.Nodes;
using Altivy.PocketRelay.Agents.ClaudeCode;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Conversation;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.ClaudeCode;

/// <summary>
/// Contrato do stream-json com mensagens gravadas do Claude Code 2.1.332 (S3-01). Uma mudanca no
/// formato do CLI quebra estes testes antes de chegar ao canal.
/// </summary>
[Trait("Category", "Unit")]
public sealed class StreamJsonContractTest
{
    private const string SessionId = "0123456789abcdef0123456789abcdef";
    private readonly StreamJsonTranslator _translator = new(SessionId, new ManualTimeProvider(DateTimeOffset.UnixEpoch));

    [Fact]
    public void AllowedToolTurnBecomesOneToolActivityAndTurnWithFinalText()
    {
        var events = TranslateFixture("permission-allow.jsonl");

        _translator.AgentSessionId.ShouldNotBeNullOrEmpty();
        events.Count.ShouldBe(2);
        var tool = events[0].ShouldBeOfType<ToolActivity>();
        tool.ToolName.ShouldBe("Write");
        tool.Status.ShouldBe(ToolActivityStatus.Succeeded);
        tool.Detail.ShouldStartWith("file_path: /home/dev/projetos/exemplo/teste.txt\ncontent: pocket-relay\n\n→ File created successfully");
        var turn = events[1].ShouldBeOfType<TurnCompleted>();
        turn.FinalText.ShouldBe("feito");
        turn.Duration.ShouldBe(TimeSpan.FromMilliseconds(6037));
        turn.CostUsd.ShouldBe(0.0914494m);
    }

    [Fact]
    public void ToolApprovedInTheChannelShowsOnlyTheResult()
    {
        var lines = FixtureLines("permission-allow.jsonl").ToArray();
        var toolUseId = JsonNode.Parse(lines.First(line => line.Contains("can_use_tool", StringComparison.Ordinal)))!["request"]!["tool_use_id"]!.GetValue<string>();
        _translator.RecordDecision(toolUseId, approved: true);

        var tool = Translate(lines).OfType<ToolActivity>().ShouldHaveSingleItem();

        tool.Detail.ShouldStartWith("File created successfully");
    }

    [Fact]
    public void ToolDeniedInTheChannelIsNotRepeated()
    {
        var lines = FixtureLines("denied-multi-turn.jsonl").ToArray();
        var toolUseId = JsonNode.Parse(lines[0])!["message"]!["content"]![0]!["id"]!.GetValue<string>();
        _translator.RecordDecision(toolUseId, approved: false);

        Translate(lines).Select(Describe).ShouldBe(["turn negado", "turn segundo"]);
    }

    [Fact]
    public void ToolFailureWithoutChannelDecisionIsReportedAndEachTurnCarriesItsText()
    {
        var events = TranslateFixture("denied-multi-turn.jsonl");

        events.Select(Describe).ShouldBe(["tool Write Failed", "turn negado", "turn segundo"]);
    }

    [Fact]
    public void InterruptedTurnEndsWithoutErrorAndNextTurnUsesResultText()
    {
        var events = TranslateFixture("interrupt.jsonl");

        events.Select(Describe).ShouldBe(["turn", "turn depois-da-interrupcao"]);
    }

    [Fact]
    public void TextBlocksAreAggregatedAndTheLastGoesWithTheTurn()
    {
        var events = Translate(
            """{"type":"assistant","message":{"content":[{"type":"text","text":"um"},{"type":"thinking","thinking":"..."}]}}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"dois"}]}}""",
            """{"type":"result","subtype":"success","is_error":false,"result":"dois"}""");

        events.Select(Describe).ShouldBe(["text um", "turn dois"]);
    }

    [Theory]
    [InlineData("File created successfully at: /a/r4.txt (file state is current in your context — no need to Read it back)", "File created successfully at: /a/r4.txt")]
    [InlineData("saida (normal)", "saida (normal)")]
    public void ModelHintsAreRemovedFromToolResults(string raw, string shown) =>
        StreamJsonTranslator.WithoutModelHints(raw).ShouldBe(shown);

    [Fact]
    public void ErrorResultBecomesAgentError()
    {
        var events = Translate("""{"type":"result","subtype":"error_max_turns","is_error":true,"terminal_reason":"max_turns"}""");

        events[0].ShouldBeOfType<AgentError>().Message.ShouldContain("error_max_turns");
        events[1].ShouldBeOfType<TurnCompleted>().CostUsd.ShouldBeNull();
    }

    [Fact]
    public void ArgumentsAlwaysRouteApprovalsToTheHost()
    {
        var options = new ClaudeCodeOptions { Model = "sonnet" };

        var created = StreamJson.Arguments(options, "id-1", resume: false);
        string.Join(' ', created).ShouldBe(
            "-p --input-format stream-json --output-format stream-json --verbose --permission-prompts host "
            + "--permission-mode manual --permission-prompt-tool stdio --setting-sources project --session-id id-1 --model sonnet");
        StreamJson.Arguments(new ClaudeCodeOptions(), "id-1", resume: true).ShouldContain("--resume");
        StreamJson.Arguments(new ClaudeCodeOptions(), "id-1", resume: true).ShouldNotContain("--session-id");
    }

    [Fact]
    public void HostMessagesMatchTheRecordedProtocol()
    {
        StreamJson.Initialize().ToJsonString()
            .ShouldBe("""{"type":"control_request","request_id":"relay-init","request":{"subtype":"initialize","hooks":null}}""");
        StreamJson.UserMessage("oi").ToJsonString()
            .ShouldBe("""{"type":"user","message":{"role":"user","content":"oi"}}""");
        StreamJson.Interrupt("i-1").ToJsonString()
            .ShouldBe("""{"type":"control_request","request_id":"i-1","request":{"subtype":"interrupt"}}""");
        StreamJson.Allow("r-1", JsonNode.Parse("""{"command":"ls"}""")).ToJsonString()
            .ShouldBe("""{"type":"control_response","response":{"subtype":"success","request_id":"r-1","response":{"behavior":"allow","updatedInput":{"command":"ls"}}}}""");
        StreamJson.Deny("r-1", "nao").ToJsonString()
            .ShouldBe("""{"type":"control_response","response":{"subtype":"success","request_id":"r-1","response":{"behavior":"deny","message":"nao"}}}""");
    }

    internal static IEnumerable<string> FixtureLines(string name) =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "ClaudeCode", "Fixtures", name)).Where(line => line.Length > 0);

    private List<ConversationEvent> TranslateFixture(string name) => Translate([.. FixtureLines(name)]);

    private List<ConversationEvent> Translate(params string[] lines) =>
        [.. lines.SelectMany(line => _translator.Translate(JsonNode.Parse(line)!.AsObject()))];

    private static string Describe(ConversationEvent conversationEvent) => conversationEvent switch
    {
        ToolActivity tool => $"tool {tool.ToolName} {tool.Status}",
        AgentText text => text.Final ? $"text {text.Text} final" : $"text {text.Text}",
        TurnCompleted turn => turn.FinalText is null ? "turn" : $"turn {turn.FinalText}",
        AgentError error => $"error {error.Message}",
        _ => conversationEvent.GetType().Name,
    };
}
