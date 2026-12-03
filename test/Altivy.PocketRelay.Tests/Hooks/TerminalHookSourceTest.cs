using System.Text.Json.Nodes;
using Altivy.PocketRelay.Agents.Hooks;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Tests.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Hooks;

[Trait("Category", "Unit")]
public sealed class TerminalHookSourceTest
{
    private const string SessionId = "502ea45b-8276-42d5-96b6-f8a184a2591d";
    private readonly ConversationBus _bus = new();
    private readonly PresenceState _presence = new(new InMemoryChannelState());

    [Fact]
    public async Task PresentModeLeavesEverythingWithTheTerminal()
    {
        var source = Source();

        (await source.HandleAsync(Permission(), CancellationToken.None)).ShouldBe(HookResponse.None);
        (await source.HandleAsync(Stop(), CancellationToken.None)).ShouldBe(HookResponse.None);

        _bus.Reader.TryRead(out _).ShouldBeFalse();
        source.Type.ShouldBe("claude-hooks");
        source.Capabilities.ShouldBe(AgentCapabilities.Approvals | AgentCapabilities.Notifications | AgentCapabilities.Conversation);
    }

    [Fact]
    public async Task AwayPermissionBecomesCardAndApproveAllows()
    {
        await _presence.SetAwayAsync(true, CancellationToken.None);
        var source = Source();

        var answer = source.HandleAsync(Permission(), CancellationToken.None);
        var interaction = (await NextAsync()).ShouldBeOfType<PermissionRequest>().Interaction;

        interaction.Kind.ShouldBe(InteractionKind.ToolConfirmation);
        interaction.Title.ShouldBe("Claude Code no terminal quer usar Write");
        interaction.Message.ShouldContain("Pasta: /srv/projetos/api");
        interaction.Message.ShouldContain("content: ok");
        interaction.Origin.ShouldBe(new InteractionOrigin("terminal", "claude-code", "terminal", SessionId, "/srv/projetos/api"));
        source.IsPending(interaction).ShouldBeTrue();

        (await source.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None))
            .ShouldBe(DispatchStatus.Accepted);

        (await answer.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(new HookResponse(HookDecisions.Allow));
        (await NextAsync()).ShouldBeOfType<TerminalNotice>().Text.ShouldBe("✅ Aprovado (terminal): Write /srv/projetos/api/a.txt");
        source.IsPending(interaction).ShouldBeFalse();
        (await source.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Approve, null), CancellationToken.None))
            .ShouldBe(DispatchStatus.Unavailable);
    }

    [Fact]
    public async Task AwayDenyAndUnknownDecision()
    {
        await _presence.SetAwayAsync(true, CancellationToken.None);
        var source = Source();

        var answer = source.HandleAsync(Permission(), CancellationToken.None);
        var interaction = (await NextAsync()).ShouldBeOfType<PermissionRequest>().Interaction;
        (await source.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Accept, []), CancellationToken.None))
            .ShouldBe(DispatchStatus.Rejected);
        (await source.ResolveAsync(interaction, new InteractionAnswer(InteractionDecisions.Deny, null), CancellationToken.None))
            .ShouldBe(DispatchStatus.Accepted);

        var response = await answer.WaitAsync(TimeSpan.FromSeconds(5));
        response.Decision.ShouldBe(HookDecisions.Deny);
        response.Message.ShouldBe("Recusado pelo usuário no Pocket Relay.");
        (await NextAsync()).ShouldBeOfType<TerminalNotice>().Text.ShouldStartWith("⛔ Recusado (terminal)");
    }

    [Fact]
    public async Task UnansweredRequestGoesBackToTheTerminal()
    {
        await _presence.SetAwayAsync(true, CancellationToken.None);
        var source = Source(TimeSpan.FromMilliseconds(50));

        var answer = source.HandleAsync(Permission(), CancellationToken.None);
        var interaction = (await NextAsync()).ShouldBeOfType<PermissionRequest>().Interaction;

        (await answer.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(HookResponse.None);
        (await NextAsync()).ShouldBeOfType<TerminalNotice>().Text.ShouldStartWith("⏱️ Sem resposta no prazo; o pedido continua no terminal");
        source.IsPending(interaction).ShouldBeFalse();
    }

    [Fact]
    public async Task ClientThatGivesUpCancelsTheRequest()
    {
        await _presence.SetAwayAsync(true, CancellationToken.None);
        var source = Source();
        using var closed = new CancellationTokenSource();

        var answer = source.HandleAsync(Permission(), closed.Token);
        var interaction = (await NextAsync()).ShouldBeOfType<PermissionRequest>().Interaction;
        await closed.CancelAsync();

        (await answer.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(HookResponse.None);
        source.IsPending(interaction).ShouldBeFalse();
    }

    [Fact]
    public async Task AwayStopAndIdleBecomeNoticesButPermissionPromptDoesNot()
    {
        await _presence.SetAwayAsync(true, CancellationToken.None);
        var source = Source();

        _ = await source.HandleAsync(Stop(), CancellationToken.None);
        var stop = (await NextAsync()).ShouldBeOfType<TerminalNotice>();
        stop.SessionId.ShouldBe(SessionId);
        stop.Title.ShouldBe("Sessão do terminal concluiu o turno");
        stop.Text.ShouldBe("Feito.\n\nPasta: /srv/projetos/api");

        _ = await source.HandleAsync(Notification("idle_prompt", "Claude is waiting for your input"), CancellationToken.None);
        (await NextAsync()).ShouldBeOfType<TerminalNotice>().Title.ShouldBe("Sessão do terminal aguardando você");

        _ = await source.HandleAsync(Notification("permission_prompt", "Claude needs your permission"), CancellationToken.None);
        _bus.Reader.TryRead(out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{"file_path":"/a/b.txt","content":"x"}""", "Write /a/b.txt")]
    [InlineData("""{"command":"npm test","description":"testes"}""", "Write npm test")]
    [InlineData("""{"pattern":"x"}""", "Write")]
    public void SummaryNamesTheTarget(string input, string expected) =>
        TerminalHookSource.Summary("Write", JsonNode.Parse(input)).ShouldBe(expected);

    private TerminalHookSource Source(TimeSpan? timeToLive = null) =>
        new("terminal", _presence, _bus, TimeProvider.System, timeToLive ?? TimeSpan.FromMinutes(15), NullLogger<TerminalHookSource>.Instance, new FixedChannelSupport(false, "teste"));

    private async Task<ConversationEvent> NextAsync() =>
        await _bus.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    private static HookRequest Permission() => Request("PermissionRequest", """
        {"session_id":"502ea45b-8276-42d5-96b6-f8a184a2591d","cwd":"/srv/projetos/api","hook_event_name":"PermissionRequest",
         "tool_name":"Write","tool_input":{"file_path":"/srv/projetos/api/a.txt","content":"ok"}}
        """);

    private static HookRequest Stop() => Request("Stop", """
        {"session_id":"502ea45b-8276-42d5-96b6-f8a184a2591d","cwd":"/srv/projetos/api","hook_event_name":"Stop","last_assistant_message":"Feito."}
        """);

    private static HookRequest Notification(string type, string message) => Request("Notification", $$"""
        {"session_id":"{{SessionId}}","cwd":"/srv/projetos/api","hook_event_name":"Notification","message":"{{message}}","notification_type":"{{type}}"}
        """);

    private static HookRequest Request(string hookEvent, string payload) => new(hookEvent, JsonNode.Parse(payload)!.AsObject());
}

/// <summary>Resposta fixa do detector de channels.</summary>
internal sealed class FixedChannelSupport(bool available, string reason) : IChannelSupportProbe
{
    public int Calls { get; private set; }

    public ValueTask<ChannelSupport> GetAsync(CancellationToken cancellationToken)
    {
        Calls++;
        return ValueTask.FromResult(new ChannelSupport(available, reason));
    }
}
