using System.Collections.Concurrent;
using Altivy.PocketRelay.Agents.AgentHost.Discovery;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Agents.AgentHost.Chats;

/// <summary>
/// Agente <c>agent-host</c> (VS Code): conduz pelo canal chats que já existem no Agent Host
/// (<c>/conectar</c>), um <see cref="AgentHostChat"/> por sessão, e continua respondendo aos pedidos
/// do chat fixo de <c>AgentHost:ChatChannel</c> quando ele estiver configurado.
/// </summary>
internal sealed partial class AgentHostConnector : IAttachableAgent, IInteractionSource, IAsyncDisposable
{
    /// <summary>Sessões do Agent Host lidas por <c>/chats</c>.</summary>
    internal const int ChatListSessionLimit = 30;

    private readonly AgentHostSource _fixedChat;
    private readonly IChatDiscovery _discovery;
    private readonly AgentHostRuntime _runtime;
    private readonly ConcurrentDictionary<string, AgentHostChat> _chats = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly ILogger<AgentHostConnector> _logger;

    public AgentHostConnector(
        AgentHostSource fixedChat,
        IChatDiscovery discovery,
        IAhpConnectionFactory connections,
        ISecretFileReader secrets,
        IConversationBus bus,
        TimeProvider timeProvider,
        IOptions<RelayOptions> options,
        ILoggerFactory loggers,
        IHealthReporter? health = null)
    {
        _fixedChat = fixedChat;
        _discovery = discovery;
        _runtime = new AgentHostRuntime(connections, secrets, bus, timeProvider, options.Value.AgentHost, loggers, health);
        _logger = loggers.CreateLogger<AgentHostConnector>();
    }

    public string Name => _fixedChat.Name;

    public string Type => SourceTypes.AgentHost;

    public AgentCapabilities Capabilities =>
        AgentCapabilities.Approvals | AgentCapabilities.Questions | AgentCapabilities.Conversation | AgentCapabilities.Notifications;

    internal int ConnectedChats => _chats.Count;

    public async Task<IReadOnlyList<AgentConversation>> ListConversationsAsync(CancellationToken cancellationToken)
    {
        var chats = await _discovery.ListAsync(_runtime.Options, ChatListSessionLimit, cancellationToken);
        return [.. chats
            .Where(chat => !IsFixedChat(chat.ChatResource))
            .Select(chat => new AgentConversation(chat.ChatResource, Title(chat), chat.WorkingDirectory))];
    }

    public async Task<string?> StartAsync(StartSessionRequest request, CancellationToken cancellationToken)
    {
        if (request.Resume is not { } chatChannel || !chatChannel.StartsWith(AhpProtocol.ChatScheme, StringComparison.Ordinal))
            throw new InvalidOperationException("O agente agent-host só conduz chats existentes: use /chats e /conectar.");

        if (IsFixedChat(chatChannel))
            throw new InvalidOperationException("O chat de AgentHost:ChatChannel já é observado pelo Relay; escolha outro chat.");

        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (_chats.TryGetValue(request.SessionId, out var running))
            {
                running.MirrorAll = request.MirrorAll;
                return running.ChatChannel;
            }

            var chat = new AgentHostChat(Name, request, _runtime);
            try
            {
                await chat.StartAsync(cancellationToken);
            }
            catch
            {
                await chat.DisposeAsync();
                throw;
            }

            _chats[request.SessionId] = chat;
            LogStarted(request.SessionId[..8]);
            return chat.ChatChannel;
        }
        finally
        {
            _ = _startLock.Release();
        }
    }

    public async Task SendAsync(AgentSession session, UserMessage message, CancellationToken cancellationToken)
    {
        if (!_chats.TryGetValue(session.Id, out var chat))
        {
            if (session.AgentSessionId is null)
                throw new InvalidOperationException("A sessão não tem chat do VS Code para conectar.");

            _ = await StartAsync(new StartSessionRequest(session.Id, session.Folder, session.AgentSessionId, session.MirrorAll), cancellationToken);
            chat = _chats[session.Id];
        }

        await chat.SendAsync(message.Text, cancellationToken);
    }

    public Task InterruptAsync(AgentSession session, CancellationToken cancellationToken) =>
        _chats.TryGetValue(session.Id, out var chat) ? chat.InterruptAsync(cancellationToken) : Task.CompletedTask;

    public async Task StopAsync(AgentSession session, CancellationToken cancellationToken)
    {
        if (_chats.TryRemove(session.Id, out var chat))
            await chat.DisposeAsync();
    }

    /// <summary>A conversa continua no VS Code: não há comando de terminal.</summary>
    public string TerminalCommand(AgentSession session) =>
        $"Continue no VS Code, no chat {session.AgentSessionId} (pasta {session.Folder}). O Relay parou de conduzir esse chat.";

    public void SetMirror(AgentSession session, bool mirrorAll)
    {
        if (_chats.TryGetValue(session.Id, out var chat))
            chat.MirrorAll = mirrorAll;
    }

    public bool IsPending(PendingInteraction interaction) =>
        _chats.TryGetValue(interaction.Origin.Session, out var chat)
            ? chat.IsPending(interaction.Key)
            : _fixedChat.IsPending(interaction);

    public Task<DispatchStatus> ResolveAsync(PendingInteraction interaction, InteractionAnswer answer, CancellationToken cancellationToken) =>
        _chats.TryGetValue(interaction.Origin.Session, out var chat)
            ? chat.ResolveAsync(interaction, answer, cancellationToken)
            : _fixedChat.ResolveAsync(interaction, answer, cancellationToken);

    /// <summary>Volta a conduzir, depois de um reinício do Relay, as sessões que estavam com ele.</summary>
    internal async Task RecoverAsync(IEnumerable<AgentSession> sessions, CancellationToken cancellationToken)
    {
        foreach (var session in sessions.Where(item => item.Agent == Name
            && item.Owner == SessionOwner.Relay
            && item.Status is not (SessionStatus.Stopped or SessionStatus.Failed)
            && item.AgentSessionId is not null))
        {
            try
            {
                _ = await StartAsync(new StartSessionRequest(session.Id, session.Folder, session.AgentSessionId, session.MirrorAll), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogRecoverFailed(session.ShortId, exception.GetType().Name);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        var chats = _chats.Values.ToArray();
        _chats.Clear();
        foreach (var chat in chats)
            await chat.DisposeAsync();

        _startLock.Dispose();
    }

    private bool IsFixedChat(string chatChannel) =>
        _runtime.Options.ChatChannel.Length > 0 && string.Equals(_runtime.Options.ChatChannel, chatChannel, StringComparison.Ordinal);

    private static string Title(DiscoveredChat chat) =>
        !string.IsNullOrWhiteSpace(chat.ChatTitle) ? chat.ChatTitle
        : !string.IsNullOrWhiteSpace(chat.SessionTitle) ? chat.SessionTitle
        : "(sem título)";

    [LoggerMessage(EventId = 2015, Level = LogLevel.Information, Message = "Sessão {SessionId} passou a conduzir um chat do Agent Host.")]
    private partial void LogStarted(string sessionId);

    [LoggerMessage(EventId = 2016, Level = LogLevel.Warning, Message = "Sessão {SessionId} não voltou ao chat do Agent Host após o reinício ({Reason}).")]
    private partial void LogRecoverFailed(string sessionId, string reason);
}

/// <summary>Reconecta, na partida do Relay, os chats que estavam sendo conduzidos.</summary>
internal sealed partial class AgentHostChatRecovery(
    IAgentCatalog catalog,
    Application.Sessions.ISessionStore store,
    ILogger<AgentHostChatRecovery> logger) : BackgroundService
{
    private readonly ILogger<AgentHostChatRecovery> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var connector = catalog.All.OfType<AgentHostConnector>().FirstOrDefault();
        if (connector is null)
            return;

        var sessions = await store.ListAsync(stoppingToken);
        await connector.RecoverAsync(sessions, stoppingToken);
        if (connector.ConnectedChats > 0)
            LogRecovered(connector.ConnectedChats);
    }

    [LoggerMessage(EventId = 2017, Level = LogLevel.Information, Message = "{Count} chat(s) do Agent Host retomado(s) após o reinício.")]
    private partial void LogRecovered(int count);
}
