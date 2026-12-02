using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Domain.Conversation;

namespace Altivy.PocketRelay.Agents.AgentHost.Chats;

/// <summary>
/// Traduz as ações AHP de um chat do VS Code para eventos de conversa, no mesmo formato dos outros
/// conectores: o texto (em <c>chat/responsePart</c> e <c>chat/delta</c>) é agregado por bloco e o
/// último bloco vai junto com o fim do turno; cada ferramenta vira um aviso quando termina; a
/// ferramenta recusada pelo canal não gera aviso. Segue os turnos iniciados por este cliente e,
/// com o espelho em "tudo", também os iniciados no VS Code. Pensamento (<c>reasoning</c>) e uso de
/// tokens não são publicados.
/// </summary>
internal sealed class AhpChatTranslator(string sessionId, string clientId, TimeProvider timeProvider)
{
    private readonly object _sync = new();
    private readonly HashSet<string> _relayTurns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _decisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolState> _tools = new(StringComparer.Ordinal);
    private readonly StringBuilder _text = new();
    private string? _textPart;
    private string? _followed;
    private string? _activeTurn;
    private string? _partError;
    private JsonElement? _model;
    private DateTimeOffset _followedStart;
    private volatile bool _mirrorAll;

    /// <summary>Espelho: <see langword="true"/> segue também os turnos iniciados no VS Code (a partir do próximo turno).</summary>
    public bool MirrorAll
    {
        get => _mirrorAll;
        set => _mirrorAll = value;
    }

    /// <summary>Turno em andamento no chat, de qualquer origem.</summary>
    public string? ActiveTurn
    {
        get
        {
            lock (_sync)
                return _activeTurn;
        }
    }

    /// <summary>
    /// Modelo a enviar no próximo turno: o do seletor do chat (<c>draft.model</c>) na assinatura ou
    /// reconexão, depois o do último <c>chat/turnStarted</c> que trouxe modelo. Sem ele, o host pode
    /// falhar ao criar a sessão do modelo ("Session was not created with authentication info").
    /// </summary>
    public JsonElement? Model
    {
        get
        {
            lock (_sync)
                return _model;
        }
    }

    /// <summary>Registra o turno que este cliente vai iniciar, antes do eco do host.</summary>
    public void ExpectRelayTurn(string turnId)
    {
        lock (_sync)
            _ = _relayTurns.Add(turnId);
    }

    /// <summary>Esquece o turno que o host recusou.</summary>
    public void ForgetRelayTurn(string turnId)
    {
        lock (_sync)
            _ = _relayTurns.Remove(turnId);
    }

    /// <summary>Registra a decisão do canal para a ferramenta <paramref name="toolCallId"/>.</summary>
    public void RecordDecision(string toolCallId, bool approved) => _decisions[toolCallId] = approved;

    /// <summary>
    /// Recria o turno ativo a partir do estado do chat (assinatura ou reconexão). Um turno seguido que
    /// terminou enquanto a conexão estava fora é encerrado com o texto final gravado no estado.
    /// </summary>
    public IReadOnlyList<ConversationEvent> Reset(JsonElement chatState)
    {
        var events = new List<ConversationEvent>();
        lock (_sync)
        {
            var active = chatState.ValueKind == JsonValueKind.Object
                && chatState.TryGetProperty("activeTurn", out var activeTurn)
                && activeTurn.ValueKind == JsonValueKind.Object
                    ? JsonReader.GetString(activeTurn, "id")
                    : null;
            if (_followed is not null && !string.Equals(_followed, active, StringComparison.Ordinal))
            {
                _ = _text.Clear();
                _ = _text.Append(FinalTextFromState(chatState, _followed));
                CompleteFollowed(events, null);
            }

            _model = ModelFromState(chatState) ?? _model;
            _activeTurn = active;
            if (active is not null && _followed is null && (_relayTurns.Contains(active) || _mirrorAll))
                Follow(active);
        }

        return events;
    }

    public IReadOnlyList<ConversationEvent> Translate(JsonElement parameters)
    {
        var events = new List<ConversationEvent>();
        if (parameters.ValueKind != JsonValueKind.Object
            || JsonReader.HasProperty(parameters, "rejectionReason")
            || !parameters.TryGetProperty("action", out var action)
            || action.ValueKind != JsonValueKind.Object)
            return events;

        var type = JsonReader.GetString(action, "type");
        var turnId = JsonReader.GetString(action, "turnId");
        lock (_sync)
        {
            if (type == AhpProtocol.TurnStarted)
            {
                StartTurn(parameters, action, turnId, events);
                return events;
            }

            if (turnId is null || !string.Equals(turnId, _followed, StringComparison.Ordinal))
            {
                if ((type is AhpProtocol.TurnComplete or AhpProtocol.TurnCancelled or AhpProtocol.ChatError)
                    && string.Equals(turnId, _activeTurn, StringComparison.Ordinal))
                    _activeTurn = null;

                return events;
            }

            switch (type)
            {
                case AhpProtocol.ResponsePart:
                    ApplyPart(action);
                    break;
                case AhpProtocol.Delta:
                    if (string.Equals(JsonReader.GetString(action, "partId"), _textPart, StringComparison.Ordinal))
                        _ = _text.Append(JsonReader.GetString(action, "content"));

                    break;
                case AhpProtocol.ToolCallStart:
                    FlushText(events);
                    if (JsonReader.GetString(action, "toolCallId") is { } startId)
                        _tools[startId] = new ToolState(JsonReader.GetString(action, "displayName") ?? JsonReader.GetString(action, "toolName") ?? "ferramenta");

                    break;
                case AhpProtocol.ToolCallReady:
                    RememberInput(action);
                    break;
                case AhpProtocol.ToolCallComplete:
                    CompleteTool(action, events);
                    break;
                case AhpProtocol.ChatError:
                    FailFollowed(action, events);
                    break;
                case AhpProtocol.TurnCancelled:
                    _ = _text.Append(_text.Length > 0 ? "\n\n" : string.Empty).Append("(turno interrompido)");
                    CompleteFollowed(events, Duration(action));
                    break;
                case AhpProtocol.TurnComplete:
                    CompleteFollowed(events, Duration(action));
                    break;
                default:
                    break;
            }
        }

        return events;
    }

    private void StartTurn(JsonElement parameters, JsonElement action, string? turnId, List<ConversationEvent> events)
    {
        if (turnId is null)
            return;

        _activeTurn = turnId;
        if (action.TryGetProperty("message", out var sent) && ModelOf(sent) is { } model)
            _model = model;

        var fromRelay = _relayTurns.Contains(turnId) || IsOwnEcho(parameters);
        if (_followed is not null && !string.Equals(_followed, turnId, StringComparison.Ordinal))
            CompleteFollowed(events, null);

        if (fromRelay)
        {
            Follow(turnId);
            return;
        }

        if (!_mirrorAll)
            return;

        Follow(turnId);
        var text = action.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            ? JsonReader.GetString(message, "text")
            : null;
        // Só o aviso da mensagem: um cartão de estado ("Busy") a cada turno espelhado seria ruído.
        events.Add(new RelayNotice(sessionId, Now, $"💬 Mensagem no VS Code: {text}"));
    }

    private void Follow(string turnId)
    {
        _followed = turnId;
        _followedStart = Now;
        _ = _text.Clear();
        _textPart = null;
        _partError = null;
        _tools.Clear();
    }

    private void ApplyPart(JsonElement action)
    {
        if (!action.TryGetProperty("part", out var part) || part.ValueKind != JsonValueKind.Object)
            return;

        var kind = JsonReader.GetString(part, "kind");
        if (kind == "error")
        {
            _partError = NestedMessage(part) ?? _partError;
            return;
        }

        if (kind != "markdown")
            return;

        var partId = JsonReader.GetString(part, "id");
        if (!string.Equals(partId, _textPart, StringComparison.Ordinal) && _text.Length > 0)
            _ = _text.Append("\n\n");

        _textPart = partId;
        _ = _text.Append(JsonReader.GetString(part, "content"));
    }

    private void FailFollowed(JsonElement action, List<ConversationEvent> events)
    {
        var message = ErrorMessage(action) ?? _partError ?? "erro sem detalhes";
        events.Add(new AgentError(sessionId, Now, $"O turno falhou no VS Code: {message}"));
        CompleteFollowed(events, Duration(action));
    }

    private void RememberInput(JsonElement action)
    {
        if (JsonReader.GetString(action, "toolCallId") is not { } id)
            return;

        var tool = _tools.GetValueOrDefault(id) ?? new ToolState("ferramenta");
        var input = JsonReader.GetString(action, "toolInput");
        tool.Input = input is { Length: > 0 } ? PrettyJson(input) : MarkdownText(action, "invocationMessage");
        _tools[id] = tool;
    }

    private void CompleteTool(JsonElement action, List<ConversationEvent> events)
    {
        if (JsonReader.GetString(action, "toolCallId") is not { } id)
            return;

        var tool = _tools.Remove(id, out var known) ? known : new ToolState("ferramenta");
        var decided = _decisions.TryRemove(id, out var approved);
        if (decided && !approved)
            return;

        var hasResult = action.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object;
        var success = !hasResult || !result.TryGetProperty("success", out var flag) || flag.ValueKind != JsonValueKind.False;
        var outcome = hasResult ? MarkdownText(result, "pastTenseMessage") ?? ErrorMessage(result) : null;
        var detail = (tool.Input, outcome) switch
        {
            ({ Length: > 0 } input, { Length: > 0 } done) when !decided => $"{input}\n\n→ {done}",
            ({ Length: > 0 } input, _) when !decided => input,
            (_, { Length: > 0 } done) => done,
            _ => string.Empty,
        };
        events.Add(new ToolActivity(sessionId, Now, tool.Name, detail, success ? ToolActivityStatus.Succeeded : ToolActivityStatus.Failed));
    }

    private void FlushText(List<ConversationEvent> events)
    {
        var text = _text.ToString().Trim();
        _ = _text.Clear();
        _textPart = null;
        if (text.Length > 0)
            events.Add(new AgentText(sessionId, Now, text, Final: false));
    }

    private void CompleteFollowed(List<ConversationEvent> events, TimeSpan? duration)
    {
        var finalText = _text.ToString().Trim();
        events.Add(new TurnCompleted(sessionId, Now, duration ?? (Now - _followedStart), null, finalText.Length == 0 ? null : finalText));
        if (_followed is not null)
            _ = _relayTurns.Remove(_followed);

        if (string.Equals(_activeTurn, _followed, StringComparison.Ordinal))
            _activeTurn = null;

        _followed = null;
        _ = _text.Clear();
        _textPart = null;
        _partError = null;
        _tools.Clear();
    }

    private bool IsOwnEcho(JsonElement parameters) =>
        parameters.TryGetProperty("origin", out var origin)
        && origin.ValueKind == JsonValueKind.Object
        && string.Equals(JsonReader.GetString(origin, "clientId"), clientId, StringComparison.Ordinal);

    /// <summary>Texto markdown do último turno <paramref name="turnId"/> gravado no estado do chat.</summary>
    internal static string FinalTextFromState(JsonElement chatState, string turnId)
    {
        if (chatState.ValueKind != JsonValueKind.Object
            || !chatState.TryGetProperty("turns", out var turns)
            || turns.ValueKind != JsonValueKind.Array)
            return string.Empty;

        foreach (var turn in turns.EnumerateArray())
        {
            if (turn.ValueKind != JsonValueKind.Object
                || !string.Equals(JsonReader.GetString(turn, "id"), turnId, StringComparison.Ordinal)
                || !turn.TryGetProperty("responseParts", out var parts)
                || parts.ValueKind != JsonValueKind.Array)
                continue;

            return parts.EnumerateArray()
                .Where(part => part.ValueKind == JsonValueKind.Object && JsonReader.GetString(part, "kind") == "markdown")
                .Select(part => JsonReader.GetString(part, "content"))
                .LastOrDefault(content => !string.IsNullOrWhiteSpace(content)) ?? string.Empty;
        }

        return string.Empty;
    }

    private static string? MarkdownText(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object => JsonReader.GetString(value, "markdown") ?? JsonReader.GetString(value, "value"),
            _ => null,
        };
    }

    /// <summary>
    /// Mensagem de erro em <c>part.error.message</c> (forma gravada pelo Agent Host 1.148.0),
    /// <c>part.message</c>, <c>error.message</c> ou <c>message</c>.
    /// </summary>
    private static string? ErrorMessage(JsonElement element) =>
        element.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Object && NestedMessage(part) is { } fromPart
            ? fromPart
            : NestedMessage(element);

    private static string? NestedMessage(JsonElement element)
    {
        if (element.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
            && JsonReader.GetString(error, "message") is { Length: > 0 } nested)
            return nested;

        return JsonReader.GetString(element, "message") is { Length: > 0 } message ? message : null;
    }

    /// <summary>Modelo do seletor (<c>draft.model</c>) ou, sem ele, o do último turno que trouxe modelo.</summary>
    internal static JsonElement? ModelFromState(JsonElement chatState)
    {
        if (chatState.ValueKind != JsonValueKind.Object)
            return null;

        if (chatState.TryGetProperty("draft", out var draft) && ModelOf(draft) is { } selected)
            return selected;

        if (!chatState.TryGetProperty("turns", out var turns) || turns.ValueKind != JsonValueKind.Array)
            return null;

        JsonElement? last = null;
        foreach (var turn in turns.EnumerateArray())
        {
            if (turn.ValueKind == JsonValueKind.Object && turn.TryGetProperty("message", out var message) && ModelOf(message) is { } used)
                last = used;
        }

        return last;
    }

    private static JsonElement? ModelOf(JsonElement container) =>
        container.ValueKind == JsonValueKind.Object
        && container.TryGetProperty("model", out var model)
        && model.ValueKind == JsonValueKind.Object
        && JsonReader.GetString(model, "id") is { Length: > 0 }
            ? model.Clone()
            : null;

    private static TimeSpan? Duration(JsonElement action) =>
        action.TryGetProperty("duration", out var duration) && duration.TryGetDouble(out var milliseconds) && milliseconds > 0
            ? TimeSpan.FromMilliseconds(milliseconds)
            : null;

    private static string PrettyJson(string json)
    {
        try
        {
            return JsonText.Pretty(System.Text.Json.Nodes.JsonNode.Parse(json));
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private DateTimeOffset Now => timeProvider.GetUtcNow();

    private sealed class ToolState(string name)
    {
        public string Name { get; } = name;

        public string? Input { get; set; }
    }
}
