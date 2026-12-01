using System.Collections.Concurrent;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Agents.Acp;

/// <summary>
/// Agente <c>acp</c> (ex.: <c>copilot --acp</c>): conduz sessões pelo canal, um processo por
/// sessão, e responde aos pedidos de permissão. Uma mensagem para sessão sem processo (ex.: após
/// reinício do Relay) recria o processo com <c>session/load</c>.
/// </summary>
internal sealed partial class AcpConnector(string name, IReadOnlyList<string> commandLine, AcpRuntime runtime)
    : IConversationalAgent, IInteractionSource, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, AcpSession> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly ILogger<AcpConnector> _logger = runtime.Loggers.CreateLogger<AcpConnector>();

    public string Name => name;

    public string Type => SourceTypes.Acp;

    public AgentCapabilities Capabilities => AgentCapabilities.Approvals | AgentCapabilities.Conversation | AgentCapabilities.Notifications;

    internal int RunningSessions => _sessions.Count;

    public async Task<string?> StartAsync(StartSessionRequest request, CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (_sessions.TryGetValue(request.SessionId, out var running))
                return running.AgentSessionId;

            var launch = new AgentLaunch(commandLine[0], request.Folder, [.. commandLine.Skip(1)]);
            var session = await AcpSession.StartAsync(new AcpSessionStart(name, request, runtime.Processes.Start(launch), OnExited), runtime, cancellationToken);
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
                throw new InvalidOperationException("A sessão não tem processo nem id para retomar.");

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

    /// <summary>
    /// Copilot CLI: <c>cd &lt;pasta&gt; &amp;&amp; copilot --resume &lt;id&gt;</c>. Para outro agente ACP, o
    /// mesmo executável com <c>--resume</c> (ajuste conforme o CLI do agente).
    /// </summary>
    public string TerminalCommand(AgentSession session) =>
        $"cd {ShellText.Quote(session.Folder)} && {Path.GetFileName(commandLine[0])} --resume {session.AgentSessionId}";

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

    private async Task StopQuietlyAsync(AcpSession running)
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

    private void OnExited(AcpSession session) =>
        _ = _sessions.TryRemove(new KeyValuePair<string, AcpSession>(session.SessionId, session));

    [LoggerMessage(EventId = 3311, Level = LogLevel.Information, Message = "Sessão {SessionId} do agente ACP iniciada (retomada={Resumed}).")]
    private partial void LogStarted(string sessionId, bool resumed);
}

/// <summary>Um <see cref="AcpConnector"/> por agente <c>acp</c> habilitado em <c>Relay:Agents</c>.</summary>
internal sealed class AcpConnectors : IAsyncDisposable
{
    public AcpConnectors(
        IAgentProcessFactory processes,
        IConversationBus bus,
        TimeProvider timeProvider,
        IOptions<RelayOptions> options,
        ILoggerFactory loggers)
    {
        var relay = options.Value;
        var runtime = new AcpRuntime(processes, bus, timeProvider, relay.Acp, relay.RequestTimeToLive, loggers);
        All = [.. relay.EffectiveAgents()
            .Where(source => source.Enabled && string.Equals(source.Type, SourceTypes.Acp, StringComparison.Ordinal))
            .Select(source => new AcpConnector(source.Name, source.CommandLine(), runtime))];
    }

    public IReadOnlyList<AcpConnector> All { get; }

    public async ValueTask DisposeAsync()
    {
        foreach (var connector in All)
            await connector.DisposeAsync();
    }
}
