using System.Collections.Concurrent;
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

namespace Altivy.PocketRelay.Agents.ClaudeCode;

/// <summary>Dependencias comuns as sessoes de uma fonte <c>claude-code</c>.</summary>
internal sealed record ClaudeCodeRuntime(
    IAgentProcessFactory Processes,
    IConversationBus Bus,
    TimeProvider TimeProvider,
    ClaudeCodeOptions Options,
    TimeSpan PermissionTimeToLive,
    ILoggerFactory Loggers);

/// <summary>Dados de inicio de uma <see cref="ClaudeCodeSession"/>.</summary>
/// <param name="SourceName">Fonte configurada (vai em <see cref="InteractionOrigin.Source"/>).</param>
/// <param name="Request">Sessao do Relay e pasta.</param>
/// <param name="AgentSessionId">Id da conversa no Claude Code.</param>
/// <param name="Process">Processo ja iniciado.</param>
/// <param name="Exited">Chamado quando a leitura da saida termina.</param>
internal sealed record ClaudeCodeSessionStart(
    string SourceName,
    StartSessionRequest Request,
    string AgentSessionId,
    IAgentProcess Process,
    Action<ClaudeCodeSession> Exited);

/// <summary>
/// Uma sessao do Relay ligada a um processo <c>claude -p</c>: le a saida stream-json, publica os
/// eventos no barramento e responde aos pedidos de permissao com a decisao do canal. Pedido sem
/// resposta dentro do prazo e recusado (falha fechada).
/// </summary>
internal sealed partial class ClaudeCodeSession : IAsyncDisposable
{
    private static readonly TimeSpan s_publishTimeout = TimeSpan.FromSeconds(10);
    private readonly string _sourceName;
    private readonly StartSessionRequest _request;
    private readonly IAgentProcess _process;
    private readonly ClaudeCodeRuntime _runtime;
    private readonly StreamJsonTranslator _translator;
    private readonly ConcurrentDictionary<string, PendingPermission> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger<ClaudeCodeSession> _logger;
    private readonly Action<ClaudeCodeSession> _exited;
    private Task _reader = Task.CompletedTask;
    private volatile bool _stopping;

    internal ClaudeCodeSession(ClaudeCodeSessionStart start, ClaudeCodeRuntime runtime)
    {
        _sourceName = start.SourceName;
        _request = start.Request;
        _process = start.Process;
        _runtime = runtime;
        _exited = start.Exited;
        AgentSessionId = start.AgentSessionId;
        _translator = new StreamJsonTranslator(start.Request.SessionId, runtime.TimeProvider);
        _logger = runtime.Loggers.CreateLogger<ClaudeCodeSession>();
    }

    /// <summary>Cria a sessao e aguarda o <c>initialize</c>; em falha, encerra o processo.</summary>
    public static async Task<ClaudeCodeSession> StartAsync(ClaudeCodeSessionStart start, ClaudeCodeRuntime runtime, CancellationToken cancellationToken)
    {
        var session = new ClaudeCodeSession(start, runtime);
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

    public string SessionId => _request.SessionId;

    /// <summary>Id da conversa no Claude Code (o <c>system/init</c> confirma o valor).</summary>
    public string AgentSessionId { get; private set; }

    /// <summary>Inicia a leitura da saida e aguarda a resposta ao <c>initialize</c>.</summary>
    internal async Task InitializeAsync(CancellationToken cancellationToken)
    {
        _reader = Task.Run(ReadAsync, CancellationToken.None);
        await WriteAsync(StreamJson.Initialize(), cancellationToken);
        await _initialized.Task.WaitAsync(_runtime.Options.StartTimeout, _runtime.TimeProvider, cancellationToken);
    }

    public Task SendAsync(string text, CancellationToken cancellationToken) =>
        WriteAsync(StreamJson.UserMessage(text), cancellationToken);

    public Task InterruptAsync(CancellationToken cancellationToken) =>
        WriteAsync(StreamJson.Interrupt($"relay-interrupt-{Guid.NewGuid():N}"), cancellationToken);

    public bool IsPending(string requestId) => _pending.ContainsKey(requestId);

    /// <summary>Entrega Aprovar/Recusar ao pedido <c>can_use_tool</c> original.</summary>
    public async Task<DispatchStatus> ResolveAsync(string requestId, string decision, CancellationToken cancellationToken)
    {
        if (decision is not (InteractionDecisions.Approve or InteractionDecisions.Deny))
            return DispatchStatus.Rejected;

        if (!_pending.TryRemove(requestId, out var permission))
            return DispatchStatus.Unavailable;

        var approved = decision == InteractionDecisions.Approve;
        var response = approved
            ? StreamJson.Allow(requestId, permission.Input)
            : StreamJson.Deny(requestId, StreamJson.DeniedMessage);
        try
        {
            RecordDecision(permission, approved);
            await WriteAsync(response, cancellationToken);
            await PublishAsync(new RelayNotice(_request.SessionId, Now, $"{(approved ? "✅ Aprovado" : "⛔ Recusado")}: {permission.Summary}"));
            return DispatchStatus.Accepted;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            LogWriteFailed(exception.GetType().Name);
            return DispatchStatus.Unavailable;
        }
    }

    /// <summary>Fecha a entrada (o CLI grava a conversa e sai); depois do prazo, encerra o processo.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        _pending.Clear();
        try
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                _process.CloseInput();
            }
            finally
            {
                _ = _writeLock.Release();
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // O processo ja saiu.
        }

        if (!await _process.WaitForExitAsync(_runtime.Options.StopTimeout, cancellationToken))
            _process.Kill();

        await _reader.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        await _lifetime.CancelAsync();
        _process.Kill();
        await _reader.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _process.DisposeAsync();
        _lifetime.Dispose();
        _writeLock.Dispose();
    }

    private async Task ReadAsync()
    {
        try
        {
            await foreach (var line in _process.ReadLinesAsync(_lifetime.Token))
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

    /// <summary>Trata uma mensagem de saida; separado para os testes de contrato com mensagens gravadas.</summary>
    internal async Task HandleAsync(JsonObject message)
    {
        switch (StreamJsonTranslator.Text(message, "type"))
        {
            case "control_response":
                OnControlResponse(message["response"] as JsonObject);
                return;
            case "control_request":
                await OnControlRequestAsync(message);
                return;
            case "control_cancel_request":
                if (StreamJsonTranslator.Text(message, "request_id") is { } cancelled)
                    _ = _pending.TryRemove(cancelled, out _);

                return;
            default:
                break;
        }

        foreach (var conversationEvent in _translator.Translate(message))
            await PublishAsync(conversationEvent);

        if (_translator.AgentSessionId is { } confirmed)
            AgentSessionId = confirmed;
    }

    private void OnControlResponse(JsonObject? response)
    {
        if (response is null || StreamJsonTranslator.Text(response, "request_id") != StreamJson.InitializeRequestId)
            return;

        if (StreamJsonTranslator.Text(response, "subtype") == "success")
            _ = _initialized.TrySetResult();
        else
            _ = _initialized.TrySetException(new InvalidOperationException("O Claude Code recusou o initialize."));
    }

    private async Task OnControlRequestAsync(JsonObject message)
    {
        var requestId = StreamJsonTranslator.Text(message, "request_id");
        if (requestId is null || message["request"] is not JsonObject request)
            return;

        if (StreamJsonTranslator.Text(request, "subtype") != "can_use_tool")
        {
            // Pedidos que o Relay nao trata (hooks, MCP do SDK) sao recusados para o CLI nao esperar.
            await WriteAsync(StreamJson.Error(requestId, "Pedido não suportado pelo Pocket Relay."), _lifetime.Token);
            return;
        }

        var input = request["input"]?.DeepClone();
        var tool = StreamJsonTranslator.Text(request, "display_name") ?? StreamJsonTranslator.Text(request, "tool_name") ?? "ferramenta";
        var description = StreamJsonTranslator.Text(request, "description");
        var toolUseId = StreamJsonTranslator.Text(request, "tool_use_id");
        _pending[requestId] = new PendingPermission(input, toolUseId, string.IsNullOrEmpty(description) ? tool : $"{tool} {description}");
        var details = JsonText.Pretty(input);
        var interaction = new PendingInteraction(
            InteractionKind.ToolConfirmation,
            requestId,
            toolUseId,
            $"Claude Code quer usar {tool}",
            string.IsNullOrEmpty(description) ? details : $"{description}\n\n{details}",
            [],
            RequiresExternalUrl: false)
        {
            Origin = new InteractionOrigin(_sourceName, SourceTypes.ClaudeCode, "Pocket Relay", _request.SessionId, _request.Folder),
        };
        await PublishAsync(new PermissionRequest(_request.SessionId, Now, interaction));
        _ = ExpireAsync(requestId);
    }

    private async Task ExpireAsync(string requestId)
    {
        try
        {
            await Task.Delay(_runtime.PermissionTimeToLive, _runtime.TimeProvider, _lifetime.Token);
            if (!_pending.TryRemove(requestId, out var permission))
                return;

            LogPermissionExpired();
            RecordDecision(permission, approved: false);
            await WriteAsync(StreamJson.Deny(requestId, StreamJson.ExpiredMessage), _lifetime.Token);
            await PublishAsync(new RelayNotice(_request.SessionId, Now, $"⏱️ Sem resposta no prazo, recusado: {permission.Summary}"));
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Sessao encerrada: o pedido morre com o processo.
        }
    }

    private async Task OnExitedAsync()
    {
        _pending.Clear();
        var code = _process.ExitCode;
        var described = code?.ToString(CultureInfo.InvariantCulture) ?? "?";
        _ = _initialized.TrySetException(new InvalidOperationException($"O Claude Code terminou antes de iniciar (código {described})."));
        if (!_stopping)
        {
            LogUnexpectedExit(code);
            await PublishAsync(new AgentError(_request.SessionId, Now, $"O processo do Claude Code terminou (código {described}). Use /retomar para continuar."));
            await PublishAsync(new SessionStateChanged(_request.SessionId, Now, SessionStatus.Failed, SessionOwner.Relay));
        }

        _exited(this);
    }

    private async Task WriteAsync(JsonObject message, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _process.WriteLineAsync(message.ToJsonString(), cancellationToken);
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

    private void RecordDecision(PendingPermission permission, bool approved)
    {
        if (permission.ToolUseId is { } toolUseId)
            _translator.RecordDecision(toolUseId, approved);
    }

    /// <summary>Pedido <c>can_use_tool</c> aguardando o canal: entrada original, ferramenta e resumo para o aviso.</summary>
    private sealed record PendingPermission(JsonNode? Input, string? ToolUseId, string Summary);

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

    [LoggerMessage(EventId = 3111, Level = LogLevel.Warning, Message = "Linha invalida na saida do Claude Code ({Length} caracteres) ignorada.")]
    private partial void LogInvalidLine(int length);

    [LoggerMessage(EventId = 3112, Level = LogLevel.Warning, Message = "Falha ao ler a saida do Claude Code: {ExceptionType}.")]
    private partial void LogReadFailed(string exceptionType);

    [LoggerMessage(EventId = 3113, Level = LogLevel.Warning, Message = "Falha ao responder ao Claude Code: {ExceptionType}.")]
    private partial void LogWriteFailed(string exceptionType);

    [LoggerMessage(EventId = 3114, Level = LogLevel.Information, Message = "Pedido de permissao do Claude Code sem resposta no prazo; recusado.")]
    private partial void LogPermissionExpired();

    [LoggerMessage(EventId = 3115, Level = LogLevel.Warning, Message = "O processo do Claude Code terminou inesperadamente (codigo {ExitCode}).")]
    private partial void LogUnexpectedExit(int? exitCode);

    [LoggerMessage(EventId = 3116, Level = LogLevel.Warning, Message = "Evento {EventType} do Claude Code descartado: barramento indisponivel.")]
    private partial void LogPublishDropped(string eventType);
}
