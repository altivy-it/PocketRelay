using System.Text.Json.Nodes;
using System.Threading.Channels;
using Altivy.PocketRelay.Agents.Hooks;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Altivy.PocketRelay.Tests.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Hooks;

/// <summary>Conversa pelo canal com uma sessão do terminal aberta com o channel (S3-10), sem socket.</summary>
[Trait("Category", "Unit")]
public sealed class TerminalChannelSourceTest
{
    private const string ClaudeSession = "502ea45b-8276-42d5-96b6-f8a184a2591d";
    private const string Folder = "/srv/projetos/api";
    private static readonly ChannelIdentity s_owner = new("teams", TestData.ObjectId, TestData.TenantId);

    private readonly ConversationBus _bus = new();
    private readonly PresenceState _presence = new(new InMemoryChannelState());
    private readonly Channel<string?> _fromServer = Channel.CreateUnbounded<string?>();
    private readonly Channel<JsonObject> _toServer = Channel.CreateUnbounded<JsonObject>();
    private readonly AgentSession _session = AgentSession.Create("terminal", Folder, DateTimeOffset.UnixEpoch) with { AgentSessionId = ClaudeSession };

    [Fact]
    public async Task OpenChannelIsAnnouncedListedAndAttachable()
    {
        var source = Source();
        var serving = OpenAsync(source);

        var notice = (await NextAsync()).ShouldBeOfType<TerminalNotice>();
        notice.Text.ShouldContain("/conectar 502ea45b terminal");
        var chat = (await source.ListConversationsAsync(CancellationToken.None)).ShouldHaveSingleItem();
        chat.ShouldBe(new AgentConversation(ClaudeSession, "sessão do terminal em api", Folder));

        (await source.StartAsync(new StartSessionRequest(_session.Id, Folder, ClaudeSession), CancellationToken.None)).ShouldBe(ClaudeSession);
        source.OpenChannels.ShouldHaveSingleItem().RelaySessionId.ShouldBe(_session.Id);
        (await source.DescribeAsync(CancellationToken.None))!.ShouldContain("1 aberta(s) com o canal, 1 conectada(s)");

        await CloseAsync(serving);
    }

    [Fact]
    public async Task MessageGoesToTheTerminalAndReplyAndStopComeBack()
    {
        var source = Source();
        var serving = await AttachedAsync(source);

        await source.SendAsync(_session, new UserMessage(_session.Id, DateTimeOffset.UnixEpoch, "rode os testes", s_owner), CancellationToken.None);
        var sent = await _toServer.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        sent.ToJsonString().ShouldBe($$$"""{"type":"message","content":"rode os testes","meta":{"chat_id":"{{{_session.ShortId}}}","sender":"teams"}}""");

        await _fromServer.Writer.WriteAsync("""{"type":"reply","chat_id":"x","text":"Todos os testes passaram."}""");
        var text = (await NextAsync()).ShouldBeOfType<AgentText>();
        (text.SessionId, text.Text).ShouldBe((_session.Id, "Todos os testes passaram."));

        (await source.HandleAsync(Stop("Resumo no terminal."), CancellationToken.None)).ShouldBe(HookResponse.None);
        var turn = (await NextAsync()).ShouldBeOfType<TurnCompleted>();
        turn.SessionId.ShouldBe(_session.Id);
        turn.FinalText.ShouldBeNull();

        await CloseAsync(serving);
    }

    [Fact]
    public async Task TurnWithoutReplyBringsTheLastTerminalMessage()
    {
        var source = Source();
        var serving = await AttachedAsync(source);

        await source.SendAsync(_session, new UserMessage(_session.Id, DateTimeOffset.UnixEpoch, "oi", s_owner), CancellationToken.None);
        _ = await _toServer.Reader.ReadAsync();
        _ = await source.HandleAsync(Stop("Resposta só no terminal."), CancellationToken.None);

        (await NextAsync()).ShouldBeOfType<TurnCompleted>().FinalText.ShouldBe("Resposta só no terminal.");
        await CloseAsync(serving);
    }

    [Fact]
    public async Task TerminalTurnsAppearOnlyWithMirrorAll()
    {
        var source = Source();
        var serving = await AttachedAsync(source);

        _ = await source.HandleAsync(Stop("Turno digitado no terminal."), CancellationToken.None);
        _bus.Reader.TryRead(out _).ShouldBeFalse();

        source.SetMirror(_session, mirrorAll: true);
        _ = await source.HandleAsync(Stop("Turno digitado no terminal."), CancellationToken.None);
        (await NextAsync()).ShouldBeOfType<TurnCompleted>().FinalText.ShouldBe("(turno do terminal) Turno digitado no terminal.");

        await CloseAsync(serving);
    }

    [Fact]
    public async Task PermissionComesThroughChannelAndVerdictGoesBack()
    {
        await _presence.SetAwayAsync(true, CancellationToken.None);
        var source = Source();
        var serving = await AttachedAsync(source);

        // O hook do mesmo pedido não abre um segundo cartão, mesmo no modo ausente.
        (await source.HandleAsync(Permission(), CancellationToken.None)).ShouldBe(HookResponse.None);
        _bus.Reader.TryRead(out _).ShouldBeFalse();

        await _fromServer.Writer.WriteAsync("""{"type":"permission_request","request_id":"abcde","tool_name":"Bash","description":"Rodar os testes","input_preview":"{\"command\":\"npm test\"}"}""");
        var request = (await NextAsync()).ShouldBeOfType<PermissionRequest>();
        request.SessionId.ShouldBe(_session.Id);
        request.Interaction.Title.ShouldBe("Claude Code no terminal quer usar Bash");
        request.Interaction.Message.ShouldContain("Rodar os testes");
        request.Interaction.Origin.ShouldBe(new InteractionOrigin("terminal", "claude-code", "terminal", ClaudeSession, Folder));
        source.IsPending(request.Interaction).ShouldBeTrue();

        (await source.ResolveAsync(request.Interaction, new InteractionAnswer(InteractionDecisions.Deny, null), CancellationToken.None))
            .ShouldBe(DispatchStatus.Accepted);
        (await _toServer.Reader.ReadAsync()).ToJsonString().ShouldBe("""{"type":"permission","request_id":"abcde","behavior":"deny"}""");
        source.IsPending(request.Interaction).ShouldBeFalse();

        await CloseAsync(serving);
    }

    [Fact]
    public async Task ClosedTerminalSessionStopsAndWarnsTheChannel()
    {
        var source = Source();
        var serving = await AttachedAsync(source);

        await CloseAsync(serving);

        var state = (await NextAsync()).ShouldBeOfType<SessionStateChanged>();
        (state.SessionId, state.Status, state.Owner).ShouldBe((_session.Id, SessionStatus.Stopped, SessionOwner.Terminal));
        (await NextAsync()).ShouldBeOfType<AgentError>().Message.ShouldContain("fechou");
        var error = await Should.ThrowAsync<AgentUnavailableException>(() =>
            source.SendAsync(_session, new UserMessage(_session.Id, DateTimeOffset.UnixEpoch, "oi", s_owner), CancellationToken.None));
        error.Message.ShouldContain("não está aberta com o canal");
    }

    [Fact]
    public async Task BlockedChannelsFallBackWithReason()
    {
        var source = Source(available: false);
        var serving = OpenAsync(source);

        (await NextAsync()).ShouldBeOfType<TerminalNotice>().Text.ShouldContain("channels indisponível (organização bloqueada)");
        (await source.ListConversationsAsync(CancellationToken.None)).ShouldBeEmpty();
        (await source.EmptyListHintAsync(CancellationToken.None))!.ShouldContain("/exit no terminal e /retomar");
        (await source.DescribeAsync(CancellationToken.None))!.ShouldStartWith("Sessões do terminal: fluxo atual, sem channels");
        var error = await Should.ThrowAsync<AgentUnavailableException>(() =>
            source.StartAsync(new StartSessionRequest(_session.Id, Folder, ClaudeSession), CancellationToken.None));
        error.Message.ShouldContain("/ausente");

        await CloseAsync(serving);
    }

    [Fact]
    public async Task InterruptExplainsThatOnlyTheTerminalCanStopTheTurn() =>
        (await Should.ThrowAsync<AgentUnavailableException>(() => Source().InterruptAsync(_session, CancellationToken.None)))
            .Message.ShouldContain("Esc");

    private TerminalHookSource Source(bool available = true) =>
        new("terminal", _presence, _bus, TimeProvider.System, TimeSpan.FromMinutes(15), NullLogger<TerminalHookSource>.Instance,
            new FixedChannelSupport(available, available ? "conta max" : "organização bloqueada"));

    private Task OpenAsync(TerminalHookSource source) => source.ServeChannelAsync(
        new HookRequest("ChannelOpen", JsonNode.Parse($$"""{"session_id":"{{ClaudeSession}}","cwd":"{{Folder}}","permission":true}""")!.AsObject()),
        cancellationToken => _fromServer.Reader.ReadAsync(cancellationToken).AsTask(),
        (line, cancellationToken) => _toServer.Writer.WriteAsync(line, cancellationToken).AsTask(),
        CancellationToken.None);

    private async Task<Task> AttachedAsync(TerminalHookSource source)
    {
        var serving = OpenAsync(source);
        _ = (await NextAsync()).ShouldBeOfType<TerminalNotice>();
        _ = await source.StartAsync(new StartSessionRequest(_session.Id, Folder, ClaudeSession), CancellationToken.None);
        return serving;
    }

    private async Task CloseAsync(Task serving)
    {
        await _fromServer.Writer.WriteAsync(null);
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private async Task<ConversationEvent> NextAsync() =>
        await _bus.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    private static HookRequest Stop(string last) => new("Stop", JsonNode.Parse($$"""
        {"session_id":"{{ClaudeSession}}","cwd":"{{Folder}}","hook_event_name":"Stop","last_assistant_message":"{{last}}"}
        """)!.AsObject());

    private static HookRequest Permission() => new("PermissionRequest", JsonNode.Parse($$$"""
        {"session_id":"{{{ClaudeSession}}}","cwd":"{{{Folder}}}","hook_event_name":"PermissionRequest","tool_name":"Bash","tool_input":{"command":"npm test"}}
        """)!.AsObject());
}
