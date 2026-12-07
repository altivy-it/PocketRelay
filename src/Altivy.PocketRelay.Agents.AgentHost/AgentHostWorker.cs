using System.Net.WebSockets;
using System.Text.Json;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Domain.Interactions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Agents.AgentHost;

/// <summary>
/// Fonte <c>agent-host</c>: mantem a conexao loopback com o Agent Host, observa o chat configurado
/// e enfileira os pedidos pendentes para o despachante, reconectando quando necessario.
/// </summary>
internal sealed partial class AgentHostWorker(
    IAhpConnectionFactory connectionFactory,
    IAgentHostSession session,
    IPendingInteractionTracker tracker,
    IInteractionQueue queue,
    ISecretFileReader secretReader,
    TimeProvider timeProvider,
    IOptions<RelayOptions> options,
    ILogger<AgentHostWorker> logger,
    IHealthReporter? health = null) : BackgroundService
{
    internal const string HealthComponent = "agent-host";

    private readonly AgentHostOptions _options = options.Value.AgentHost;
    // Só o chat fixo usa este worker; os chats de /conectar têm conexão própria (AgentHostChat).
    private readonly bool _enabled = options.Value.AgentHostSource() is not null && options.Value.AgentHost.ChatChannel.Length > 0;
    private readonly ILogger<AgentHostWorker> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            LogDisabled();
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunConnectionAsync(stoppingToken);
                LogDisconnected("closed");
                health?.Report(HealthComponent, HealthState.Degraded, "sem conexão com o Agent Host do VS Code; nova tentativa em instantes");
            }
            catch (Exception exception) when (IsConnectionFailure(exception))
            {
                LogDisconnected(exception.GetType().Name);
                health?.Report(HealthComponent, HealthState.Degraded, "sem conexão com o Agent Host do VS Code; nova tentativa em instantes");
            }
            finally
            {
                session.Detach();
            }

            await Task.Delay(_options.ReconnectDelay, timeProvider, stoppingToken);
        }
    }

    internal async Task RunConnectionAsync(CancellationToken cancellationToken)
    {
        var token = await secretReader.ReadTextAsync(_options.TokenFile, cancellationToken);
        await using var connection = connectionFactory.Create();
        await connection.ConnectAsync(new Uri(_options.Endpoint), token, cancellationToken);
        _ = await connection.RequestAsync(
            AhpProtocol.InitializeMethod,
            AhpActionFactory.Initialize(session.ClientId, typeof(AgentHostWorker).Assembly.GetName().Version?.ToString() ?? "0.0.0"),
            cancellationToken);
        var subscription = await connection.RequestAsync(
            AhpProtocol.SubscribeMethod,
            AhpActionFactory.Subscribe(_options.ChatChannel),
            cancellationToken);

        await EnqueueAllAsync(tracker.Reset(ReadSnapshotState(subscription)), cancellationToken);
        session.Attach(connection);
        LogConnected();
        health?.Report(HealthComponent, HealthState.Healthy, "conectado ao chat fixo do VS Code");

        await foreach (var notification in connection.Notifications.ReadAllAsync(cancellationToken))
        {
            session.OnNotification(notification);
            await EnqueueAllAsync(tracker.Apply(notification), cancellationToken);
        }
    }

    private async Task EnqueueAllAsync(IReadOnlyList<PendingInteraction> interactions, CancellationToken cancellationToken)
    {
        foreach (var interaction in interactions)
            await queue.EnqueueAsync(interaction, cancellationToken);
    }

    private static JsonElement ReadSnapshotState(JsonElement subscription) =>
        subscription.ValueKind == JsonValueKind.Object
        && subscription.TryGetProperty("snapshot", out var snapshot)
        && snapshot.ValueKind == JsonValueKind.Object
        && snapshot.TryGetProperty("state", out var state)
            ? state
            : default;

    private static bool IsConnectionFailure(Exception exception) =>
        exception is WebSocketException or AhpProtocolException or AhpConnectionClosedException
            or InvalidOperationException or IOException or JsonException or UriFormatException;

    [LoggerMessage(EventId = 2002, Level = LogLevel.Information, Message = "Conectado ao Agent Host e inscrito no chat configurado.")]
    private partial void LogConnected();

    [LoggerMessage(EventId = 2003, Level = LogLevel.Warning, Message = "Conexao com o Agent Host encerrada ({Reason}); nova tentativa em breve.")]
    private partial void LogDisconnected(string reason);

    [LoggerMessage(EventId = 2004, Level = LogLevel.Information, Message = "Sem chat fixo do Agent Host (agente agent-host ou AgentHost:ChatChannel ausente).")]
    private partial void LogDisabled();
}
