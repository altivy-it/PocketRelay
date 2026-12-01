using System.Text.Json;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Sessions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Domain;

[Trait("Category", "Unit")]
public sealed class ConversationEventTest
{
    private static readonly DateTimeOffset s_at = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, string> Events() => new()
    {
        { "user-message", Serialize(new UserMessage("s1", s_at, "rode os testes\n\tcom detalhe", new ChannelIdentity("teams", "oid", "tid"))) },
        { "agent-text", Serialize(new AgentText("s1", s_at, "Pronto.", Final: true)) },
        { "tool-activity", Serialize(new ToolActivity("s1", s_at, "Bash", "dotnet test", ToolActivityStatus.Started)) },
        { "permission-request", Serialize(new PermissionRequest("s1", s_at, TestData.ToolConfirmation())) },
        { "question", Serialize(new Question("s1", s_at, TestData.Input())) },
        { "turn-completed", Serialize(new TurnCompleted("s1", s_at, TimeSpan.FromSeconds(42), 0.12m)) },
        { "session-state", Serialize(new SessionStateChanged("s1", s_at, SessionStatus.Busy, SessionOwner.Relay)) },
        { "agent-error", Serialize(new AgentError("s1", s_at, "falhou")) },
    };

    [Theory]
    [MemberData(nameof(Events))]
    public void EventsRoundTripWithTypeDiscriminator(string type, string json)
    {
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("type").GetString().ShouldBe(type);

        var restored = JsonSerializer.Deserialize<ConversationEvent>(json)!;

        Serialize(restored).ShouldBe(json);
        restored.SessionId.ShouldBe("s1");
        restored.At.ShouldBe(s_at);
    }

    [Fact]
    public void UserMessageKeepsCompleteText()
    {
        const string Text = "rm -rf ./build && echo \"ok\"\n\tlinha 2";
        var restored = (UserMessage)JsonSerializer.Deserialize<ConversationEvent>(
            Serialize(new UserMessage("s1", s_at, Text, new ChannelIdentity("teams", "oid"))))!;

        restored.Text.ShouldBe(Text);
        restored.Sender.ShouldBe(new ChannelIdentity("teams", "oid"));
    }

    [Fact]
    public void NewSessionStartsOwnedByRelayWithShortId()
    {
        var session = AgentSession.Create("claude", "/home/u/projetos/api", s_at);

        session.Id.Length.ShouldBe(32);
        session.ShortId.ShouldBe(session.Id[..8]);
        session.Owner.ShouldBe(SessionOwner.Relay);
        session.Status.ShouldBe(SessionStatus.Starting);
        session.AgentSessionId.ShouldBeNull();
    }

    private static string Serialize(ConversationEvent value) => JsonSerializer.Serialize(value);
}
