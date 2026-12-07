using System.Net.WebSockets;
using System.Text.Json;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;

namespace Altivy.PocketRelay.Agents.AgentHost.Chats;

/// <summary>Dependências compartilhadas pelos chats conduzidos pelo conector <c>agent-host</c>.</summary>
internal sealed record AgentHostRuntime(
    IAhpConnectionFactory Connections,
    ISecretFileReader Secrets,
    IConversationBus Bus,
    TimeProvider TimeProvider,
    AgentHostOptions Options,
    ILoggerFactory Loggers,
    IHealthReporter? Health = null);

/// <summary>
/// Um chat existente do VS Code conduzido por uma sessão do Relay. Mantém a própria conexão AHP
/// (e a própria identidade de cliente), reconecta quando o host fecha a conexão, publica os pedidos
/// pendentes do chat e os eventos dos turnos seguidos, e envia mensagens com <c>chat/turnStarted</c>.
/// </summary>
internal sealed partial class AgentHostChat : IAsyncDisposable
{
    private static readonly TimeSpan s_publishTimeout = TimeSpan.FromSeconds(5);

    private readonly AgentHostRuntime _runtime;
    private readonly AgentHostSession _session;
    private readonly PendingInteractionTracker _tracker;
    private readonly AhpChatTranslator _translator;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _firstConnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ILogger<AgentHostChat> _logger;
    private Task _loop = Task.CompletedTask;

    public AgentHostChat(string sourceName, StartSessionRequest request, AgentHostRuntime runtime)
    {
        _runtime = runtime;
        SessionId = request.SessionId;
        ChatChannel = request.Resume ?? throw new ArgumentException("O chat a conectar é obrigatório.", nameof(request));
        _session = new AgentHostSession(ChatChannel, runtime.Options.EchoTimeout, runtime.TimeProvider);
        _tracker = new PendingInteractionTracker(sourceName, ChatChannel, SessionId, request.Folder);
        _translator = new AhpChatTranslator(SessionId, _session.ClientId, runtime.TimeProvider) { MirrorAll = request.MirrorAll };
        _logger = runtime.Loggers.CreateLogger<AgentHostChat>();
    }

    /// <summary>Sessão do Relay.</summary>
    public string SessionId { get; }

    /// <summary>Chat conduzido (<c>ahp-chat:/...</c>).</summary>
    public string ChatChannel { get; }

    public bool MirrorAll
    {
        get => _translator.MirrorAll;
        set => _translator.MirrorAll = value;
    }

    /// <summary>Conecta e assina o chat; falha quando a primeira conexão não for possível.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(() => RunAsync(_lifetime.Token), CancellationToken.None);
        await _firstConnection.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Inicia um turno com a mensagem; avisa no canal quando o chat está ocupado ou o host recusa.</summary>
    public async Task SendAsync(string text, CancellationToken cancellationToken)
    {
        if (_translator.ActiveTurn is not null)
        {
            await PublishAsync(new AgentError(SessionId, Now, "O chat do VS Code está no meio de um turno; espere o fim ou use /parar."));
            return;
        }

        var turnId = Guid.NewGuid().ToString();
        _translator.ExpectRelayTurn(turnId);
        var status = await _session.DispatchAsync(AhpActionFactory.TurnStarted(turnId, text, Now, _translator.Model), cancellationToken);
        if (status == DispatchStatus.Accepted)
            return;

        _translator.ForgetRelayTurn(turnId);
        LogSendFailed(SessionId[..8], status);
        await PublishAsync(new AgentError(SessionId, Now, $"O VS Code não aceitou a mensagem ({StatusText(status)}). Tente de novo em instantes."));
    }

    /// <summary>Interrompe o turno em andamento, iniciado aqui ou no VS Code.</summary>
    public async Task InterruptAsync(CancellationToken cancellationToken)
    {
        if (_translator.ActiveTurn is { } turnId)
            _ = await _session.DispatchAsync(AhpActionFactory.TurnCancelled(turnId), cancellationToken);
    }

    public bool IsPending(string key) => _tracker.IsPending(key);

    /// <summary>Entrega Aprovar/Recusar ou a resposta da pergunta ao pedido original do chat.</summary>
    public async Task<DispatchStatus> ResolveAsync(PendingInteraction interaction, InteractionAnswer answer, CancellationToken cancellationToken)
    {
        if (AgentHostSource.ToAction(interaction, answer) is not { } action)
            return DispatchStatus.Rejected;

        var status = await _session.DispatchAsync(action, cancellationToken);
        if (status != DispatchStatus.Accepted || interaction.Kind != InteractionKind.ToolConfirmation)
            return status;

        var approved = answer.Decision == InteractionDecisions.Approve;
        _translator.RecordDecision(interaction.Id, approved);
        await PublishAsync(new RelayNotice(SessionId, Now, $"{(approved ? "✅ Aprovado" : "⛔ Recusado")}: {interaction.Title}"));
        return status;
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
            // Encerramento pedido.
        }

        _lifetime.Dispose();
        _runtime.Health?.Remove(HealthComponent);
    }

    /// <summary>Componente no estado de saúde: um por chat conduzido.</summary>
    internal string HealthComponent => $"agent-host:{SessionId[..8]}";

    private void ReportDisconnected() =>
        _runtime.Health?.Report(HealthComponent, HealthState.Degraded, "sem conexão com o Agent Host do VS Code; nova tentativa em instantes");

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RunConnectionAsync(cancellationToken);
                LogDisconnected(SessionId[..8], "closed");
                ReportDisconnected();
            }
            catch (Exception exception) when (IsConnectionFailure(exception))
            {
                if (_firstConnection.TrySetException(exception))
                    return;

                LogDisconnected(SessionId[..8], exception.GetType().Name);
                ReportDisconnected();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                _session.Detach();
            }

            try
            {
                await Task.Delay(_runtime.Options.ReconnectDelay, _runtime.TimeProvider, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task RunConnectionAsync(CancellationToken cancellationToken)
    {
        var token = await _runtime.Secrets.ReadTextAsync(_runtime.Options.TokenFile, cancellationToken);
        await using var connection = _runtime.Connections.Create();
        await connection.ConnectAsync(new Uri(_runtime.Options.Endpoint), token, cancellationToken);
        _ = await connection.RequestAsync(
            AhpProtocol.InitializeMethod,
            AhpActionFactory.Initialize(_session.ClientId, typeof(AgentHostChat).Assembly.GetName().Version?.ToString() ?? "0.0.0"),
            cancellationToken);
        var subscription = await connection.RequestAsync(AhpProtocol.SubscribeMethod, AhpActionFactory.Subscribe(ChatChannel), cancellationToken);
        var state = ReadSnapshotState(subscription);
        if (state.ValueKind != JsonValueKind.Object)
            throw new AhpProtocolException($"O Agent Host não devolveu o estado do chat {ChatChannel}.");

        foreach (var conversationEvent in _translator.Reset(state))
            await PublishAsync(conversationEvent);

        await PublishPendingAsync(_tracker.Reset(state));
        _session.Attach(connection);
        _ = _firstConnection.TrySetResult();
        LogConnected(SessionId[..8]);
        _runtime.Health?.Report(HealthComponent, HealthState.Healthy, "conectado ao chat do VS Code");

        await foreach (var notification in connection.Notifications.ReadAllAsync(cancellationToken))
        {
            _session.OnNotification(notification);
            if (notification.Method != AhpProtocol.ActionNotification
                || !string.Equals(JsonReaderChannel(notification.Parameters), ChatChannel, StringComparison.Ordinal))
                continue;

            await PublishPendingAsync(_tracker.Apply(notification));
            foreach (var conversationEvent in _translator.Translate(notification.Parameters))
                await PublishAsync(conversationEvent);
        }
    }

    private async Task PublishPendingAsync(IReadOnlyList<PendingInteraction> interactions)
    {
        foreach (var interaction in interactions)
        {
            ConversationEvent pending = interaction.Kind == InteractionKind.ToolConfirmation
                ? new PermissionRequest(SessionId, Now, interaction)
                : new Question(SessionId, Now, interaction);
            await PublishAsync(pending);
        }
    }

    private async Task PublishAsync(ConversationEvent conversationEvent)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(s_publishTimeout);
        try
        {
            await _runtime.Bus.PublishAsync(conversationEvent, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            LogPublishDropped(conversationEvent.GetType().Name);
        }
    }

    private static string? JsonReaderChannel(JsonElement parameters) => AhpStateReader.GetString(parameters, "channel");

    private static JsonElement ReadSnapshotState(JsonElement subscription) =>
        subscription.ValueKind == JsonValueKind.Object
        && subscription.TryGetProperty("snapshot", out var snapshot)
        && snapshot.ValueKind == JsonValueKind.Object
        && snapshot.TryGetProperty("state", out var state)
            ? state
            : default;

    private static bool IsConnectionFailure(Exception exception) =>
        exception is WebSocketException or AhpProtocolException or AhpConnectionClosedException
            or InvalidOperationException or IOException or JsonException or UriFormatException or UnauthorizedAccessException;

    private static string StatusText(DispatchStatus status) => status switch
    {
        DispatchStatus.Rejected => "recusada pelo host",
        DispatchStatus.Unavailable => "sem conexão com o Agent Host",
        _ => "sem confirmação do host",
    };

    private DateTimeOffset Now => _runtime.TimeProvider.GetUtcNow();

    [LoggerMessage(EventId = 2011, Level = LogLevel.Information, Message = "Sessão {SessionId} conectada ao chat do Agent Host.")]
    private partial void LogConnected(string sessionId);

    [LoggerMessage(EventId = 2012, Level = LogLevel.Warning, Message = "Conexão da sessão {SessionId} com o Agent Host encerrada ({Reason}); nova tentativa em breve.")]
    private partial void LogDisconnected(string sessionId, string reason);

    [LoggerMessage(EventId = 2013, Level = LogLevel.Warning, Message = "Mensagem da sessão {SessionId} não aceita pelo Agent Host ({Status}).")]
    private partial void LogSendFailed(string sessionId, DispatchStatus status);

    [LoggerMessage(EventId = 2014, Level = LogLevel.Warning, Message = "Evento {EventType} descartado: barramento da conversa cheio.")]
    private partial void LogPublishDropped(string eventType);
}
