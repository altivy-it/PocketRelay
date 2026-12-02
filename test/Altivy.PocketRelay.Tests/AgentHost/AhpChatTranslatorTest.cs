using System.Text.Json;
using Altivy.PocketRelay.Agents.AgentHost;
using Altivy.PocketRelay.Agents.AgentHost.Chats;
using Altivy.PocketRelay.Domain.Conversation;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.AgentHost;

/// <summary>Contrato do Agent Host 1.148.0: turno real (ferramenta + resposta) gravado e sanitizado.</summary>
[Trait("Category", "Unit")]
public sealed class AhpChatTranslatorTest
{
    private const string SessionId = "0123456789abcdef0123456789abcdef";
    private const string ClientId = "cliente-relay";
    private const string RecordedTurn = "05203d8d-ee84-4137-86f8-582d8a9cabe2";
    private const string ToolCall = "toolu_01RUt4QVwEzLLkpoBbhzhMHo";

    [Fact]
    public void RelayTurnBecomesOneToolActivityAndFinalTextWithTurnEnd()
    {
        var translator = Translator();
        translator.ExpectRelayTurn(RecordedTurn);

        var events = Replay(translator, Recorded(ClientId));

        var tool = events.OfType<ToolActivity>().ShouldHaveSingleItem();
        tool.ToolName.ShouldBe("Run Shell Command");
        tool.Status.ShouldBe(ToolActivityStatus.Succeeded);
        tool.Detail.ShouldContain("ls -A | wc -l");
        tool.Detail.ShouldContain("→ Ran `ls;");
        var end = events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        end.FinalText!.ShouldStartWith("Rodei o `ls` em [relay-homolog]");
        end.FinalText.ShouldEndWith("Não há arquivos ocultos.");
        end.Duration.ShouldBe(TimeSpan.FromMilliseconds(7590));
        events.OfType<AgentText>().ShouldBeEmpty();
        events.OfType<RelayNotice>().ShouldBeEmpty();
        _ = events.Last().ShouldBeOfType<TurnCompleted>();
        translator.ActiveTurn.ShouldBeNull();
    }

    [Fact]
    public void OwnEchoIsFollowedEvenWithoutExpectingTheTurn()
    {
        var events = Replay(Translator(), Recorded(ClientId));

        _ = events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public void VsCodeTurnIsIgnoredWithMirrorOffButTracksActiveTurn()
    {
        var translator = Translator();
        var lines = Recorded("cliente-do-vscode");

        var first = translator.Translate(TestData.Json(lines[0]));
        translator.ActiveTurn.ShouldBe(RecordedTurn);
        var rest = Replay(translator, lines[1..]);

        first.ShouldBeEmpty();
        rest.ShouldBeEmpty();
        translator.ActiveTurn.ShouldBeNull();
    }

    [Fact]
    public void VsCodeTurnIsMirroredWithMirrorAll()
    {
        var translator = Translator();
        translator.MirrorAll = true;

        var events = Replay(translator, Recorded("cliente-do-vscode"));

        events[0].ShouldBeOfType<RelayNotice>().Text.ShouldBe("💬 Mensagem no VS Code: Teste de captura do Pocket Relay: rode o comando ls nesta pasta e diga quantos arquivos existem.");
        events.OfType<SessionStateChanged>().ShouldBeEmpty();
        _ = events.OfType<ToolActivity>().ShouldHaveSingleItem();
        _ = events.OfType<TurnCompleted>().ShouldHaveSingleItem().FinalText.ShouldNotBeNull();
    }

    [Fact]
    public void ToolDeniedByChannelProducesNoActivity()
    {
        var translator = Translator();
        translator.ExpectRelayTurn(RecordedTurn);
        translator.RecordDecision(ToolCall, approved: false);

        var events = Replay(translator, Recorded(ClientId));

        events.OfType<ToolActivity>().ShouldBeEmpty();
        _ = events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public void ApprovedToolShowsOnlyTheResult()
    {
        var translator = Translator();
        translator.ExpectRelayTurn(RecordedTurn);
        translator.RecordDecision(ToolCall, approved: true);

        var tool = Replay(translator, Recorded(ClientId)).OfType<ToolActivity>().ShouldHaveSingleItem();

        tool.Detail.ShouldBe("Ran `ls; echo \"---\"; ls -A | wc -l`");
    }

    [Fact]
    public void TextBeforeAToolIsPublishedAsItsOwnBlock()
    {
        var translator = Translator();
        translator.ExpectRelayTurn("t1");

        var events = Replay(translator,
        [
            Action("""{"type":"chat/turnStarted","turnId":"t1","message":{"text":"oi"}}"""),
            Action("""{"type":"chat/responsePart","turnId":"t1","part":{"kind":"reasoning","id":"r1","content":"pensando"}}"""),
            Action("""{"type":"chat/responsePart","turnId":"t1","part":{"kind":"markdown","id":"p1","content":"Vou "}}"""),
            Action("""{"type":"chat/delta","turnId":"t1","partId":"p1","content":"olhar."}"""),
            Action("""{"type":"chat/delta","turnId":"t1","partId":"r1","content":" mais"}"""),
            Action("""{"type":"chat/toolCallStart","turnId":"t1","toolCallId":"c1","toolName":"bash","displayName":"Terminal"}"""),
            Action("""{"type":"chat/toolCallComplete","turnId":"t1","toolCallId":"c1","result":{"success":false,"error":{"message":"falhou"}}}"""),
            Action("""{"type":"chat/responsePart","turnId":"t1","part":{"kind":"markdown","id":"p2","content":"Pronto."}}"""),
            Action("""{"type":"chat/turnComplete","turnId":"t1","duration":10}"""),
        ]);

        events[0].ShouldBeOfType<AgentText>().Text.ShouldBe("Vou olhar.");
        var tool = events[1].ShouldBeOfType<ToolActivity>();
        tool.Status.ShouldBe(ToolActivityStatus.Failed);
        tool.Detail.ShouldBe("falhou");
        events[2].ShouldBeOfType<TurnCompleted>().FinalText.ShouldBe("Pronto.");
    }

    [Fact]
    public void ErrorAndCancelEndTheTurn()
    {
        var translator = Translator();
        translator.ExpectRelayTurn("t1");
        translator.ExpectRelayTurn("t2");

        var failed = Replay(translator,
        [
            Action("""{"type":"chat/turnStarted","turnId":"t1","message":{"text":"oi"}}"""),
            Action("""{"type":"chat/error","turnId":"t1","duration":5,"part":{"errorType":"x","message":"sem cota"}}"""),
        ]);
        var cancelled = Replay(translator,
        [
            Action("""{"type":"chat/turnStarted","turnId":"t2","message":{"text":"oi"}}"""),
            Action("""{"type":"chat/responsePart","turnId":"t2","part":{"kind":"markdown","id":"p1","content":"Come"}}"""),
            Action("""{"type":"chat/turnCancelled","turnId":"t2","duration":5}"""),
        ]);

        failed[0].ShouldBeOfType<AgentError>().Message.ShouldContain("sem cota");
        _ = failed[1].ShouldBeOfType<TurnCompleted>();
        cancelled.ShouldHaveSingleItem().ShouldBeOfType<TurnCompleted>().FinalText.ShouldBe("Come\n\n(turno interrompido)");
        translator.ActiveTurn.ShouldBeNull();
    }

    [Fact]
    public void ErrorMessageRecordedByAgentHostIsShown()
    {
        const string Failure = "Execution failed: model resolution leaf failed: GenericFailure, Session was not created with authentication info or custom provider";
        var translator = Translator();
        translator.ExpectRelayTurn("t1");
        translator.ExpectRelayTurn("t2");

        var nested = Replay(translator,
        [
            Action("""{"type":"chat/turnStarted","turnId":"t1","message":{"text":"oi"}}"""),
            Action($$$"""{"type":"chat/error","turnId":"t1","duration":46,"part":{"kind":"error","error":{"errorType":"query","message":"{{{Failure}}}"},"resumable":true}}"""),
        ]);
        var fromPart = Replay(translator,
        [
            Action("""{"type":"chat/turnStarted","turnId":"t2","message":{"text":"oi"}}"""),
            Action($$$$"""{"type":"chat/responsePart","turnId":"t2","part":{"kind":"error","error":{"errorType":"query","message":"{{{{Failure}}}}"}}}"""),
            Action("""{"type":"chat/error","turnId":"t2","duration":17}"""),
        ]);

        nested[0].ShouldBeOfType<AgentError>().Message.ShouldBe($"O turno falhou no VS Code: {Failure}");
        fromPart[0].ShouldBeOfType<AgentError>().Message.ShouldBe($"O turno falhou no VS Code: {Failure}");
        _ = fromPart[1].ShouldBeOfType<TurnCompleted>();
    }

    [Fact]
    public void ErrorWithoutMessageSaysSo()
    {
        var translator = Translator();
        translator.ExpectRelayTurn("t1");

        var events = Replay(translator,
        [
            Action("""{"type":"chat/turnStarted","turnId":"t1","message":{"text":"oi"}}"""),
            Action("""{"type":"chat/error","turnId":"t1"}"""),
        ]);

        events[0].ShouldBeOfType<AgentError>().Message.ShouldBe("O turno falhou no VS Code: erro sem detalhes");
    }

    [Fact]
    public void ModelComesFromTheChatSelectorThenFromTheLastTurnStarted()
    {
        var translator = Translator();
        translator.Model.ShouldBeNull();

        _ = translator.Reset(TestData.Json("""
            {"turns":[{"id":"a","message":{"text":"x","model":{"id":"claude-opus-5.5"}}}],
             "draft":{"text":"","model":{"id":"auto","config":{"autoTier":"hydrafusion"}}}}
            """));
        translator.Model!.Value.GetRawText().ShouldBe("""{"id":"auto","config":{"autoTier":"hydrafusion"}}""");

        _ = translator.Translate(Action("""{"type":"chat/turnStarted","turnId":"b","message":{"text":"y","model":{"id":"gpt-5"}}}"""));
        translator.Model!.Value.GetProperty("id").GetString().ShouldBe("gpt-5");

        _ = translator.Translate(Action("""{"type":"chat/turnStarted","turnId":"c","message":{"text":"z"}}"""));
        translator.Model!.Value.GetProperty("id").GetString().ShouldBe("gpt-5");
    }

    [Fact]
    public void ModelFallsBackToTheLastTurnWhenTheSelectorHasNone()
    {
        var model = AhpChatTranslator.ModelFromState(TestData.Json("""
            {"turns":[{"id":"a","message":{"model":{"id":"claude-opus-5.5"}}},{"id":"b","message":{"text":"sem modelo"}}],"draft":{"text":""}}
            """));

        model!.Value.GetProperty("id").GetString().ShouldBe("claude-opus-5.5");
        AhpChatTranslator.ModelFromState(TestData.Json("""{"turns":[]}""")).ShouldBeNull();
    }

    [Fact]
    public void TurnStartedCarriesTheModelWhenKnown()
    {
        var model = TestData.Json("""{"id":"auto","config":{"autoTier":"hydrafusion"}}""");

        var withModel = AhpActionFactory.TurnStarted("t1", "oi", DateTimeOffset.UnixEpoch, model);
        var without = AhpActionFactory.TurnStarted("t1", "oi", DateTimeOffset.UnixEpoch);

        withModel["message"]!["model"]!.ToJsonString().ShouldBe("""{"id":"auto","config":{"autoTier":"hydrafusion"}}""");
        without["message"]!.AsObject().ContainsKey("model").ShouldBeFalse();
    }

    [Fact]
    public void RejectedActionsAndOtherTurnsAreIgnored()
    {
        var translator = Translator();
        translator.ExpectRelayTurn("t1");
        _ = translator.Translate(Action("""{"type":"chat/turnStarted","turnId":"t1","message":{"text":"oi"}}"""));

        translator.Translate(TestData.Json("""{"channel":"ahp-chat:/chat-2","rejectionReason":"x","action":{"type":"chat/turnComplete","turnId":"t1"}}""")).ShouldBeEmpty();
        translator.Translate(Action("""{"type":"chat/turnComplete","turnId":"outro"}""")).ShouldBeEmpty();
        translator.ActiveTurn.ShouldBe("t1");
    }

    [Fact]
    public void ResetFinishesTurnThatEndedWhileDisconnected()
    {
        var translator = Translator();
        translator.ExpectRelayTurn("t1");
        _ = translator.Translate(Action("""{"type":"chat/turnStarted","turnId":"t1","message":{"text":"oi"}}"""));

        var events = translator.Reset(TestData.Json("""
            {"turns":[{"id":"t1","responseParts":[{"kind":"markdown","id":"p1","content":"Primeiro"},{"kind":"toolCall"},{"kind":"markdown","id":"p2","content":"Resposta final"}]}]}
            """));

        events.ShouldHaveSingleItem().ShouldBeOfType<TurnCompleted>().FinalText.ShouldBe("Resposta final");
        translator.ActiveTurn.ShouldBeNull();
    }

    [Fact]
    public void ResetFollowsActiveTurnStartedByRelay()
    {
        var translator = Translator();
        translator.ExpectRelayTurn("t1");

        translator.Reset(TestData.Json("""{"activeTurn":{"id":"t1","responseParts":[]}}""")).ShouldBeEmpty();
        var events = translator.Translate(Action("""{"type":"chat/turnComplete","turnId":"t1"}"""));

        translator.ActiveTurn.ShouldBeNull();
        _ = events.ShouldHaveSingleItem().ShouldBeOfType<TurnCompleted>();
    }

    private static AhpChatTranslator Translator() => new(SessionId, ClientId, TimeProvider.System);

    private static List<ConversationEvent> Replay(AhpChatTranslator translator, IEnumerable<string> lines)
    {
        var events = new List<ConversationEvent>();
        foreach (var line in lines)
            events.AddRange(translator.Translate(TestData.Json(line)));

        return events;
    }

    private static List<ConversationEvent> Replay(AhpChatTranslator translator, IEnumerable<JsonElement> notifications)
    {
        var events = new List<ConversationEvent>();
        foreach (var notification in notifications)
            events.AddRange(translator.Translate(notification));

        return events;
    }

    private static string[] Recorded(string clientId) =>
        [.. File.ReadLines(Path.Combine(AppContext.BaseDirectory, "AgentHost", "Fixtures", "turn-relay-tool.jsonl"))
            .Where(line => line.Length > 0)
            .Select(line => line.Replace("{{CLIENT}}", clientId, StringComparison.Ordinal))];

    private static JsonElement Action(string action) => TestData.Json($$"""{"channel":"ahp-chat:/chat-2","action":{{action}}}""");
}
