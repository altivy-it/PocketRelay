using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Agents.Acp;

/// <summary>Dependências comuns às sessões de um agente <c>acp</c>.</summary>
internal sealed record AcpRuntime(
    IAgentProcessFactory Processes,
    IConversationBus Bus,
    TimeProvider TimeProvider,
    AcpOptions Options,
    TimeSpan PermissionTimeToLive,
    ILoggerFactory Loggers);

/// <summary>Dados de início de uma <see cref="AcpSession"/>.</summary>
/// <param name="SourceName">Agente configurado (vai em <see cref="InteractionOrigin.Source"/>).</param>
/// <param name="Request">Sessão do Relay, pasta e id a retomar.</param>
/// <param name="Process">Processo já iniciado.</param>
/// <param name="Exited">Chamado quando a leitura da saída termina.</param>
internal sealed record AcpSessionStart(string SourceName, StartSessionRequest Request, IAgentProcess Process, Action<AcpSession> Exited);

/// <summary>
/// Uma sessão do Relay ligada a um processo ACP (JSON-RPC 2.0 por linhas no stdio). O Relay é o
/// cliente: cria (<c>session/new</c>) ou retoma (<c>session/load</c>) a sessão, envia
/// <c>session/prompt</c>, cancela com <c>session/cancel</c> e responde <c>session/request_permission</c>
/// com a decisão do canal. Sem resposta no prazo, recusa (falha fechada). Não oferece acesso a
/// arquivos nem terminal ao agente: ele usa as próprias ferramentas, sempre com permissão.
/// </summary>
internal sealed partial class AcpSession : IAsyncDisposable
{
    internal const int ProtocolVersion = 1;
    private static readonly TimeSpan s_publishTimeout = TimeSpan.FromSeconds(10);
    private readonly AcpSessionStart _start;
    private readonly AcpRuntime _runtime;
    private readonly AcpTranslator _translator;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _responses = new();
    private readonly ConcurrentDictionary<string, PendingPermission> _permissions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger<AcpSession> _logger;
    private Task _reader = Task.CompletedTask;
    private long _nextId;
    private int _promptInFlight;
    private volatile bool _replaying;
    private volatile bool _stopping;

    private AcpSession(AcpSessionStart start, AcpRuntime runtime)
    {
        _start = start;
        _runtime = runtime;
        _translator = new AcpTranslator(start.Request.SessionId, runtime.TimeProvider);
        _logger = runtime.Loggers.CreateLogger<AcpSession>();
    }

    public string SessionId => _start.Request.SessionId;

    /// <summary>Id da sessão no agente (<c>sessionId</c> do ACP).</summary>
    public string? AgentSessionId { get; private set; }

    /// <summary>Nome do agente informado no <c>initialize</c> (ex.: <c>Copilot</c>).</summary>
    public string AgentTitle { get; private set; } = "Agente ACP";

    /// <summary>Inicia o processo, negocia o protocolo e cria ou carrega a sessão; em falha, encerra o processo.</summary>
    public static async Task<AcpSession> StartAsync(AcpSessionStart start, AcpRuntime runtime, CancellationToken cancellationToken)
    {
        var session = new AcpSession(start, runtime);
        try
        {
            await session.InitializeAsync(cancellationToken);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_runtime.Options.StartTimeout);
        await NegotiateAsync(timeout.Token);
    }

    private async Task NegotiateAsync(CancellationToken cancellationToken)
    {
        _reader = Task.Run(ReadAsync, CancellationToken.None);
        var initialize = await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                ["terminal"] = false,
            },
        }, cancellationToken);
        if (initialize["protocolVersion"]?.GetValue<int>() != ProtocolVersion)
            throw new InvalidOperationException($"O agente ACP não aceitou o protocolo {ProtocolVersion}.");

        AgentTitle = Text(initialize["agentInfo"] as JsonObject, "title") ?? Text(initialize["agentInfo"] as JsonObject, "name") ?? AgentTitle;
        var cwd = _start.Request.Folder;
        if (_start.Request.Resume is { } resume)
        {
            if (initialize["agentCapabilities"]?["loadSession"]?.GetValue<bool>() != true)
                throw new InvalidOperationException("O agente ACP não permite retomar sessões (loadSession).");

            // session/load repete o histórico como session/update; nada disso é publicado de novo.
            _replaying = true;
            try
            {
                _ = await RequestAsync("session/load", new JsonObject { ["sessionId"] = resume, ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }, cancellationToken);
            }
            finally
            {
                _replaying = false;
            }

            AgentSessionId = resume;
        }
        else
        {
            var created = await RequestAsync("session/new", new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }, cancellationToken);
            AgentSessionId = Text(created, "sessionId") ?? throw new InvalidOperationException("session/new sem sessionId.");
        }
    }

    /// <summary>Envia a mensagem como <c>session/prompt</c>; o fim do turno chega pela resposta.</summary>
    public async Task SendAsync(string text, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _promptInFlight, 1, 0) != 0)
        {
            await PublishAsync(new AgentError(SessionId, Now, "O agente ainda está no turno anterior; espere o fim ou use /parar."));
            return;
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            var id = Interlocked.Increment(ref _nextId);
            var response = Await(id);
            await WriteAsync(Request(id, "session/prompt", new JsonObject
            {
                ["sessionId"] = AgentSessionId,
                ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            }), cancellationToken);
            _ = FinishTurnAsync(response, started);
        }
        catch
        {
            _ = Interlocked.Exchange(ref _promptInFlight, 0);
            throw;
        }
    }

    /// <summary>Cancela o turno (<c>session/cancel</c>) e os pedidos de permissão em aberto.</summary>
    public async Task InterruptAsync(CancellationToken cancellationToken)
    {
        foreach (var requestId in _permissions.Keys)
        {
            if (_permissions.TryRemove(requestId, out var permission))
                await WriteAsync(PermissionResponse(permission.RequestId, optionId: null), cancellationToken);
        }

        await WriteAsync(Notification("session/cancel", new JsonObject { ["sessionId"] = AgentSessionId }), cancellationToken);
    }

    public bool IsPending(string requestId) => _permissions.ContainsKey(requestId);

    /// <summary>Entrega Aprovar/Recusar ao <c>session/request_permission</c> original.</summary>
    public async Task<DispatchStatus> ResolveAsync(string requestId, string decision, CancellationToken cancellationToken)
    {
        if (decision is not (InteractionDecisions.Approve or InteractionDecisions.Deny))
            return DispatchStatus.Rejected;

        if (!_permissions.TryRemove(requestId, out var permission))
            return DispatchStatus.Unavailable;

        var approved = decision == InteractionDecisions.Approve;
        try
        {
            if (permission.ToolCallId is { } toolCallId)
                _translator.RecordDecision(toolCallId, approved);

            await WriteAsync(PermissionResponse(permission.RequestId, approved ? permission.AllowOption : permission.RejectOption), cancellationToken);
            await PublishAsync(new RelayNotice(SessionId, Now, $"{(approved ? "✅ Aprovado" : "⛔ Recusado")}: {permission.Summary}"));
            return DispatchStatus.Accepted;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            LogWriteFailed(exception.GetType().Name);
            return DispatchStatus.Unavailable;
        }
    }

    /// <summary>Fecha a entrada (o agente grava a sessão e sai); depois do prazo, encerra o processo.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        _permissions.Clear();
        try
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                _start.Process.CloseInput();
            }
            finally
            {
                _ = _writeLock.Release();
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // O processo já saiu.
        }

        if (!await _start.Process.WaitForExitAsync(_runtime.Options.StopTimeout, cancellationToken))
            _start.Process.Kill();

        await _reader.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        await _lifetime.CancelAsync();
        _start.Process.Kill();
        await _reader.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _start.Process.DisposeAsync();
        _lifetime.Dispose();
        _writeLock.Dispose();
    }

    private async Task FinishTurnAsync(Task<JsonObject> response, long started)
    {
        try
        {
            var result = await response;
            foreach (var conversationEvent in _translator.Complete(Text(result, "stopReason"), Stopwatch.GetElapsedTime(started)))
                await PublishAsync(conversationEvent);
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException)
        {
            if (!_stopping)
            {
                await PublishAsync(new AgentError(SessionId, Now, $"O turno falhou: {exception.Message}"));
                foreach (var conversationEvent in _translator.Complete(null, Stopwatch.GetElapsedTime(started)))
                    await PublishAsync(conversationEvent);
            }
        }
        finally
        {
            _ = Interlocked.Exchange(ref _promptInFlight, 0);
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            await foreach (var line in _start.Process.ReadLinesAsync(_lifetime.Token))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (Parse(line) is not { } message)
                {
                    LogInvalidLine(line.Length);
                    continue;
                }

                await HandleAsync(message);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Encerramento pelo Relay.
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            LogReadFailed(exception.GetType().Name);
        }
        finally
        {
            await OnExitedAsync();
        }
    }

    /// <summary>Trata uma mensagem do agente; separado para os testes de contrato com mensagens gravadas.</summary>
    internal async Task HandleAsync(JsonObject message)
    {
        var method = Text(message, "method");
        if (method is null)
        {
            if (message["id"] is JsonValue idValue && idValue.TryGetValue<long>(out var id) && _responses.TryRemove(id, out var waiting))
            {
                if (message["error"] is JsonObject error)
                    _ = waiting.TrySetException(new InvalidOperationException(Text(error, "message") ?? "erro do agente ACP"));
                else
                    _ = waiting.TrySetResult(message["result"] as JsonObject ?? []);
            }

            return;
        }

        if (message["id"] is { } requestId)
        {
            if (method == "session/request_permission" && message["params"] is JsonObject parameters)
                await OnPermissionAsync(requestId.DeepClone(), parameters);
            else
                await WriteAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = requestId.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"{method} não é oferecido pelo Pocket Relay." },
                }, _lifetime.Token);

            return;
        }

        if (method == "session/update" && !_replaying && message["params"]?["update"] is JsonObject update)
        {
            foreach (var conversationEvent in _translator.Translate(update))
                await PublishAsync(conversationEvent);
        }
    }

    private async Task OnPermissionAsync(JsonNode requestId, JsonObject parameters)
    {
        var toolCall = parameters["toolCall"] as JsonObject ?? [];
        var options = (parameters["options"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var allow = Option(options, "allow_once") ?? Option(options, "allow_always");
        var reject = Option(options, "reject_once") ?? Option(options, "reject_always");
        var title = Text(toolCall, "title") ?? "ferramenta";
        var locations = (toolCall["locations"] as JsonArray ?? []).OfType<JsonObject>().Select(item => Text(item, "path")).OfType<string>().ToList();
        var key = requestId.ToJsonString();
        var summary = locations.Count > 0 ? $"{title} {locations[0]}" : title;
        _permissions[key] = new PendingPermission(requestId, Text(toolCall, "toolCallId"), allow, reject, summary);

        var details = JsonText.Pretty(toolCall["rawInput"]);
        var message = locations.Count == 0 ? details : $"{string.Join('\n', locations)}\n\n{details}";
        var interaction = new PendingInteraction(
            InteractionKind.ToolConfirmation,
            key,
            Text(toolCall, "toolCallId"),
            $"{AgentTitle} quer: {title}",
            message,
            [],
            RequiresExternalUrl: false)
        {
            Origin = new InteractionOrigin(_start.SourceName, AgentTitle.ToLowerInvariant(), "Pocket Relay", SessionId, _start.Request.Folder),
        };
        await PublishAsync(new PermissionRequest(SessionId, Now, interaction));
        _ = ExpireAsync(key);
    }

    private async Task ExpireAsync(string key)
    {
        try
        {
            await Task.Delay(_runtime.PermissionTimeToLive, _runtime.TimeProvider, _lifetime.Token);
            if (!_permissions.TryRemove(key, out var permission))
                return;

            LogPermissionExpired();
            if (permission.ToolCallId is { } toolCallId)
                _translator.RecordDecision(toolCallId, approved: false);

            await WriteAsync(PermissionResponse(permission.RequestId, permission.RejectOption), _lifetime.Token);
            await PublishAsync(new RelayNotice(SessionId, Now, $"⏱️ Sem resposta no prazo, recusado: {permission.Summary}"));
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Sessão encerrada: o pedido morre com o processo.
        }
    }

    private async Task OnExitedAsync()
    {
        _permissions.Clear();
        var code = _start.Process.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?";
        foreach (var waiting in _responses.Values)
            _ = waiting.TrySetException(new InvalidOperationException($"O agente ACP terminou (código {code})."));

        if (!_stopping)
        {
            LogUnexpectedExit(code);
            await PublishAsync(new AgentError(SessionId, Now, $"O processo do agente terminou (código {code}). Use /retomar para continuar."));
            await PublishAsync(new SessionStateChanged(SessionId, Now, SessionStatus.Failed, SessionOwner.Relay));
        }

        _start.Exited(this);
    }

    private async Task<JsonObject> RequestAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var response = Await(id);
        await WriteAsync(Request(id, method, parameters), cancellationToken);
        return await response.WaitAsync(cancellationToken);
    }

    private Task<JsonObject> Await(long id)
    {
        var waiting = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _responses[id] = waiting;
        return waiting.Task;
    }

    private async Task WriteAsync(JsonObject message, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _start.Process.WriteLineAsync(message.ToJsonString(), cancellationToken);
        }
        finally
        {
            _ = _writeLock.Release();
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

    internal static JsonObject Request(long id, string method, JsonObject parameters) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters };

    internal static JsonObject Notification(string method, JsonObject parameters) =>
        new() { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters };

    /// <summary>Resposta ao pedido de permissão: opção escolhida ou <c>cancelled</c> (sem opção).</summary>
    internal static JsonObject PermissionResponse(JsonNode requestId, string? optionId) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = requestId.DeepClone(),
        ["result"] = new JsonObject
        {
            ["outcome"] = optionId is null
                ? new JsonObject { ["outcome"] = "cancelled" }
                : new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId },
        },
    };

    private static string? Option(List<JsonObject> options, string kind) =>
        options.FirstOrDefault(option => Text(option, "kind") == kind) is { } found ? Text(found, "optionId") : null;

    private static string? Text(JsonObject? node, string property) =>
        node?[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject? Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private DateTimeOffset Now => _runtime.TimeProvider.GetUtcNow();

    /// <summary>Pedido <c>session/request_permission</c> aguardando o canal.</summary>
    private sealed record PendingPermission(JsonNode RequestId, string? ToolCallId, string? AllowOption, string? RejectOption, string Summary);

    [LoggerMessage(EventId = 3301, Level = LogLevel.Warning, Message = "Linha inválida na saída do agente ACP ({Length} caracteres) ignorada.")]
    private partial void LogInvalidLine(int length);

    [LoggerMessage(EventId = 3302, Level = LogLevel.Warning, Message = "Falha ao ler a saída do agente ACP: {ExceptionType}.")]
    private partial void LogReadFailed(string exceptionType);

    [LoggerMessage(EventId = 3303, Level = LogLevel.Warning, Message = "Falha ao responder ao agente ACP: {ExceptionType}.")]
    private partial void LogWriteFailed(string exceptionType);

    [LoggerMessage(EventId = 3304, Level = LogLevel.Information, Message = "Pedido de permissão do agente ACP sem resposta no prazo; recusado.")]
    private partial void LogPermissionExpired();

    [LoggerMessage(EventId = 3305, Level = LogLevel.Warning, Message = "O processo do agente ACP terminou inesperadamente (código {ExitCode}).")]
    private partial void LogUnexpectedExit(string exitCode);

    [LoggerMessage(EventId = 3306, Level = LogLevel.Warning, Message = "Evento {EventType} do agente ACP descartado: barramento indisponível.")]
    private partial void LogPublishDropped(string eventType);
}
