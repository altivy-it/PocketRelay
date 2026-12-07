using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Channels.Teams;
using Altivy.PocketRelay.Domain.Interactions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Teams;

[Trait("Category", "Unit")]
public sealed class AdaptiveCardBuilderTest
{
    private static readonly IssuedCorrelation s_correlation = new("token-opaco", "nonce", new DateTimeOffset(2025, 1, 1, 12, 15, 0, TimeSpan.Zero));
    private readonly AdaptiveCardBuilder _builder = new(TestData.Wrap(TestData.Options()));

    [Fact]
    public void NoticeShowsRepositoryAgentAndShortIdOfTheSession()
    {
        var labels = new Moq.Mock<Altivy.PocketRelay.Application.Sessions.ISessionLabels>();
        _ = labels.Setup(label => label.Describe("1a2b3c4d5e6f")).Returns("api · claude · 1a2b3c4d");
        var builder = new AdaptiveCardBuilder(TestData.Wrap(TestData.Options()), labels.Object);

        var notice = builder.BuildNotice(new Altivy.PocketRelay.Domain.Conversation.AgentText("1a2b3c4d5e6f", DateTimeOffset.UnixEpoch, "pronto", Final: true)).ShouldHaveSingleItem();
        var terminal = builder.BuildNotice(new Altivy.PocketRelay.Domain.Conversation.TerminalNotice("9f8e7d6c5b4a", DateTimeOffset.UnixEpoch, "Aviso", "texto")).ShouldHaveSingleItem();

        notice.ToJsonString().ShouldContain("api \\u00B7 claude \\u00B7 1a2b3c4d");
        terminal.ToJsonString().ShouldContain("9f8e7d6c");
        labels.Verify(label => label.Describe("9f8e7d6c5b4a"), Moq.Times.Never);
    }

    [Fact]
    public void ToolConfirmationOffersApproveAndDenyWithOpaqueReference()
    {
        var result = _builder.Build(TestData.ToolConfirmation(), s_correlation);

        result.Continuations.ShouldBeEmpty();
        var card = Card(result.Payload!);
        card["version"]!.GetValue<string>().ShouldBe("1.4");
        Decisions(card).ShouldBe(["approve", "deny"]);
        card["actions"]!.AsArray().ShouldAllBe(action => action!["data"]!["correlationToken"]!.GetValue<string>() == "token-opaco");
        result.Payload!["type"]!.GetValue<string>().ShouldBe("message");
        Relay(result.Payload).ShouldBe(("interaction", 1, 1));
    }

    [Fact]
    public void ContentIsCompleteAndUnchanged()
    {
        const string Command = "rm -rf ./build && echo \"[link](https://x.test)\"\n\tdotnet test --filter Category=Unit";
        var result = _builder.Build(TestData.ToolConfirmation(message: Command), s_correlation);

        Texts(Card(result.Payload!)).ShouldContain(Command);
        Decisions(Card(result.Payload!)).ShouldBe(["approve", "deny"]);
    }

    [Fact]
    public void CardShowsOriginFacts()
    {
        var facts = Card(_builder.Build(TestData.ToolConfirmation(), s_correlation).Payload!)["body"]!.AsArray()
            .Single(item => item!["type"]!.GetValue<string>() == "FactSet")!["facts"]!.AsArray()
            .ToDictionary(fact => fact!["title"]!.GetValue<string>(), fact => fact!["value"]!.GetValue<string>());

        facts.ShouldBe(new Dictionary<string, string>
        {
            ["Interface"] = "VS Code",
            ["Agente"] = "agent-host",
            ["Sessão"] = TestData.ChatChannel,
        });
    }

    [Fact]
    public void OversizedContentWithoutContinuationIsNotPublished()
    {
        var builder = new AdaptiveCardBuilder(TestData.Wrap(TestData.Options(options => options.Cards.MaxCardBytes = 4_000)));

        var result = builder.Build(TestData.ToolConfirmation(message: new string('x', 10_000)), s_correlation);

        result.Payload.ShouldBeNull();
        result.Oversized.ShouldBeTrue();
    }

    [Fact]
    public void OversizedContentIsSplitIntoNumberedInfoCardsBeforeTheInteractiveCard()
    {
        var builder = new AdaptiveCardBuilder(TestData.Wrap(TestData.Options(options =>
        {
            options.Cards.MaxCardBytes = 4_000;
            options.Cards.Continuation = true;
        })));
        var message = string.Join('\n', Enumerable.Range(1, 400).Select(line => $"linha {line:000} \"com aspas\" e \\barra"));

        var result = builder.Build(TestData.ToolConfirmation(message: message), s_correlation);

        _ = result.Payload.ShouldNotBeNull();
        result.Continuations.Count.ShouldBeGreaterThan(1);
        var parts = result.Continuations.Count + 1;
        var all = result.Continuations.Append(result.Payload).ToList();
        all.ShouldAllBe(payload => AdaptiveCardBuilder.Size(payload) <= 4_000);
        all.Select(Relay).ShouldBe([.. Enumerable.Range(1, parts).Select(part => (part == parts ? "interaction" : "info", part, parts))]);
        result.Continuations.ShouldAllBe(payload => Card(payload)["actions"]!.AsArray().Count == 0);
        Decisions(Card(result.Payload)).ShouldBe(["approve", "deny"]);
        string.Concat(all.Select(payload => Texts(Card(payload))[^2])).ShouldBe(message);
    }

    [Fact]
    public void SplitKeepsOriginalTextAndRespectsBudgetForLongLinesAndEscapes()
    {
        var text = string.Concat(new string('a', 5_000), "\n", new string('"', 2_000), "\u0001", "😀😀😀");

        var chunks = AdaptiveCardBuilder.Split(text, 1_000);

        string.Concat(chunks).ShouldBe(text);
        chunks.ShouldAllBe(chunk => System.Text.Encoding.UTF8.GetByteCount(JsonValue.Create(chunk).ToJsonString()) <= 1_000);
    }

    [Fact]
    public void InputRequestRendersTypedInputs()
    {
        var interaction = TestData.Input(
            TestData.Question("env", QuestionKind.SingleChoice),
            TestData.Question("tags", QuestionKind.MultiChoice, required: false),
            TestData.Question("count", QuestionKind.WholeNumber, min: 1, max: 5),
            TestData.Question("ok", QuestionKind.Toggle),
            TestData.Question("note", QuestionKind.Text));

        var card = Card(_builder.Build(interaction, s_correlation).Payload!);
        var inputs = card["body"]!.AsArray().Where(item => item!["id"] is not null).ToDictionary(item => item!["id"]!.GetValue<string>());

        inputs["env"]!["type"]!.GetValue<string>().ShouldBe("Input.ChoiceSet");
        inputs["env"]!["isMultiSelect"]!.GetValue<bool>().ShouldBeFalse();
        inputs["tags"]!["isMultiSelect"]!.GetValue<bool>().ShouldBeTrue();
        inputs["count"]!["max"]!.GetValue<double>().ShouldBe(5);
        inputs["ok"]!["type"]!.GetValue<string>().ShouldBe("Input.Toggle");
        inputs["note"]!["isRequired"]!.GetValue<bool>().ShouldBeTrue();
        Decisions(card).ShouldBe(["accept", "decline", "cancel"]);
    }

    [Fact]
    public void UnsupportedRequestsAreNotPublished()
    {
        var withUrl = TestData.Input() with { RequiresExternalUrl = true };
        var unknownQuestion = TestData.Input(TestData.Question("x", QuestionKind.Unsupported));
        var reservedId = TestData.Input(TestData.Question("correlationToken", QuestionKind.Text));

        _builder.Build(withUrl, s_correlation).Payload.ShouldBeNull();
        _builder.Build(unknownQuestion, s_correlation).Payload.ShouldBeNull();
        _builder.Build(reservedId, s_correlation).Payload.ShouldBeNull();
    }

    private static JsonObject Card(JsonObject payload) => payload["attachments"]![0]!["content"]!.AsObject();

    private static (string Kind, int Part, int Parts) Relay(JsonObject payload) =>
        (payload["relay"]!["kind"]!.GetValue<string>(), payload["relay"]!["part"]!.GetValue<int>(), payload["relay"]!["parts"]!.GetValue<int>());

    // TextBlocks na ordem; o conteudo do pedido e o penultimo (o ultimo e a nota de rodape).
    private static List<string> Texts(JsonObject card) =>
        [.. card["body"]!.AsArray().Where(item => item!["type"]!.GetValue<string>() == "TextBlock").Select(item => item!["text"]!.GetValue<string>())];

    private static List<string> Decisions(JsonObject card) =>
        [.. card["actions"]!.AsArray().Select(action => action!["data"]!["decision"]!.GetValue<string>())];
}
