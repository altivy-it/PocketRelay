using System.Collections.Concurrent;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Agents.ClaudeCode;

/// <summary>
/// Fonte <c>claude-code</c>: conduz sessoes do Claude Code pelo canal (um processo por sessao) e
/// responde aos pedidos de permissao. O processo e recriado com <c>--resume</c> quando chega uma
/// mensagem para uma sessao sem processo (ex.: apos reinicio do Relay).
/// </summary>
internal sealed partial class ClaudeCodeConnector(string name, ClaudeCodeRuntime runtime) : IConversationalAgent, IInteractionSource, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ClaudeCodeSession> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly ILogger<ClaudeCodeConnector> _logger = runtime.Loggers.CreateLogger<ClaudeCodeConnector>();

    public string Name => name;

    public string Type => SourceTypes.ClaudeCode;

    public AgentCapabilities Capabilities => AgentCapabilities.Approvals | AgentCapabilities.Conversation | AgentCapabilities.Notifications;

    /// <summary>Sessoes com processo em execucao.</summary>
    internal int RunningSessions => _sessions.Count;

    public async Task<string?> StartAsync(StartSessionRequest request, CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (_sessions.TryGetValue(request.SessionId, out var running))
                return running.AgentSessionId;

            var agentSessionId = request.Resume ?? Guid.NewGuid().ToString();
            var launch = new AgentLaunch(
                runtime.Options.Executable,
                request.Folder,
                StreamJson.Arguments(runtime.Options, agentSessionId, resume: request.Resume is not null));
            var session = await ClaudeCodeSession.StartAsync(
                new ClaudeCodeSessionStart(name, request, agentSessionId, runtime.Processes.Start(launch), OnExited),
                runtime,
                cancellationToken);
            _sessions[request.SessionId] = session;
            LogStarted(request.SessionId[..8], request.Resume is not null);
            return session.AgentSessionId;
        }
        finally
        {
            _ = _startLock.Release();
        }
    }

    public async Task SendAsync(AgentSession session, UserMessage message, CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(session.Id, out var running))
        {
            if (session.AgentSessionId is null)
                throw new InvalidOperationException("A sessao nao tem processo nem id para retomar.");

            _ = await StartAsync(new StartSessionRequest(session.Id, session.Folder, session.AgentSessionId), cancellationToken);
            running = _sessions[session.Id];
        }

        await running.SendAsync(message.Text, cancellationToken);
    }

    public Task InterruptAsync(AgentSession session, CancellationToken cancellationToken) =>
        _sessions.TryGetValue(session.Id, out var running) ? running.InterruptAsync(cancellationToken) : Task.CompletedTask;

    public async Task StopAsync(AgentSession session, CancellationToken cancellationToken)
    {
        if (!_sessions.TryRemove(session.Id, out var running))
            return;

        await running.StopAsync(cancellationToken);
        await running.DisposeAsync();
    }

    /// <summary><c>cl -d &lt;pasta&gt; -r &lt;id&gt;</c>: alias do <c>claude-tmux</c> (workstation-ansible) que retoma a conversa.</summary>
    public string TerminalCommand(AgentSession session) =>
        $"cl -d {ShellText.Quote(session.Folder)} -r {session.AgentSessionId}";

    public bool IsPending(PendingInteraction interaction) =>
        _sessions.TryGetValue(interaction.Origin.Session, out var running) && running.IsPending(interaction.Id);

    public Task<DispatchStatus> ResolveAsync(PendingInteraction interaction, InteractionAnswer answer, CancellationToken cancellationToken) =>
        _sessions.TryGetValue(interaction.Origin.Session, out var running)
            ? running.ResolveAsync(interaction.Id, answer.Decision, cancellationToken)
            : Task.FromResult(DispatchStatus.Unavailable);

    public async ValueTask DisposeAsync()
    {
        var sessions = _sessions.Values.ToArray();
        _sessions.Clear();
        foreach (var running in sessions)
            await StopQuietlyAsync(running);

        _startLock.Dispose();
    }

    private async Task StopQuietlyAsync(ClaudeCodeSession running)
    {
        using var timeout = new CancellationTokenSource(runtime.Options.StopTimeout);
        try
        {
            await running.StopAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // DisposeAsync encerra o processo.
        }
        finally
        {
            await running.DisposeAsync();
        }
    }

    private void OnExited(ClaudeCodeSession session) =>
        _ = _sessions.TryRemove(new KeyValuePair<string, ClaudeCodeSession>(session.SessionId, session));

    [LoggerMessage(EventId = 3121, Level = LogLevel.Information, Message = "Sessao {SessionId} do Claude Code iniciada (retomada={Resumed}).")]
    private partial void LogStarted(string sessionId, bool resumed);
}

/// <summary>Um <see cref="ClaudeCodeConnector"/> por fonte <c>claude-code</c> habilitada em <c>Relay:Sources</c>.</summary>
internal sealed class ClaudeCodeConnectors : IAsyncDisposable
{
    public ClaudeCodeConnectors(
        IAgentProcessFactory processes,
        Application.Conversation.IConversationBus bus,
        TimeProvider timeProvider,
        IOptions<RelayOptions> options,
        ILoggerFactory loggers)
    {
        var relay = options.Value;
        var runtime = new ClaudeCodeRuntime(processes, bus, timeProvider, relay.ClaudeCode, relay.RequestTimeToLive, loggers);
        All = [.. relay.EffectiveAgents()
            .Where(source => source.Enabled && string.Equals(source.Type, SourceTypes.ClaudeCode, StringComparison.Ordinal))
            .Select(source => new ClaudeCodeConnector(source.Name, runtime))];
    }

    public IReadOnlyList<ClaudeCodeConnector> All { get; }

    public async ValueTask DisposeAsync()
    {
        foreach (var connector in All)
            await connector.DisposeAsync();
    }
}
