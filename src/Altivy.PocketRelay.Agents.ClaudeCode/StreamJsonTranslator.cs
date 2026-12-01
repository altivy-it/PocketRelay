using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Domain.Conversation;

namespace Altivy.PocketRelay.Agents.ClaudeCode;

/// <summary>
/// Traduz as mensagens de saida do stream-json (<c>system</c>, <c>assistant</c>, <c>user</c>,
/// <c>result</c>) para eventos de conversa. O texto e agregado por bloco: cada bloco so e publicado
/// quando o proximo comeca, e o ultimo bloco do turno vai junto com <see cref="TurnCompleted"/>.
/// Cada ferramenta vira um unico <see cref="ToolActivity"/> quando termina (entrada e resultado);
/// a ferramenta recusada pelo canal nao gera aviso, porque o cartao de permissao ja mostrou tudo.
/// Conteudo completo, sem truncar (decisao do produto); o canal divide quando necessario.
/// </summary>
internal sealed partial class StreamJsonTranslator(string sessionId, TimeProvider timeProvider)
{
    private readonly Dictionary<string, (string Name, JsonNode? Input)> _tools = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _decisions = new(StringComparer.Ordinal);
    private string? _pendingText;
    private bool _textInTurn;

    /// <summary>Id da conversa no Claude Code, informado pelo <c>system/init</c>.</summary>
    public string? AgentSessionId { get; private set; }

    /// <summary>Registra a decisao do canal para a ferramenta <paramref name="toolUseId"/> (<c>tool_use_id</c>).</summary>
    public void RecordDecision(string toolUseId, bool approved) => _decisions[toolUseId] = approved;

    public IReadOnlyList<ConversationEvent> Translate(JsonObject message)
    {
        var events = new List<ConversationEvent>();
        switch (Text(message, "type"))
        {
            case "system" when Text(message, "subtype") == "init":
                AgentSessionId = Text(message, "session_id") ?? AgentSessionId;
                break;
            case "assistant":
                TranslateAssistant(message, events);
                break;
            case "user":
                TranslateToolResults(message, events);
                break;
            case "result":
                TranslateResult(message, events);
                break;
            default:
                break;
        }

        return events;
    }

    private void TranslateAssistant(JsonObject message, List<ConversationEvent> events)
    {
        foreach (var block in Content(message))
        {
            switch (Text(block, "type"))
            {
                case "text" when Text(block, "text") is { Length: > 0 } text:
                    FlushText(events);
                    _pendingText = text;
                    break;
                case "tool_use":
                    FlushText(events);
                    if (Text(block, "id") is { } id)
                        _tools[id] = (Text(block, "name") ?? "ferramenta", block["input"]?.DeepClone());

                    break;
                default:
                    break;
            }
        }
    }

    private void TranslateToolResults(JsonObject message, List<ConversationEvent> events)
    {
        foreach (var block in Content(message))
        {
            if (Text(block, "type") != "tool_result")
                continue;

            var id = Text(block, "tool_use_id") ?? string.Empty;
            var (name, input) = _tools.Remove(id, out var known) ? known : ("ferramenta", null);
            var decided = _decisions.TryRemove(id, out var approved);
            if (decided && !approved)
                continue;

            var failed = block["is_error"] is JsonValue error && error.TryGetValue<bool>(out var isError) && isError;
            var result = WithoutModelHints(ResultText(block["content"]));
            var detail = decided || input is null ? result : $"{JsonText.Pretty(input)}\n\n→ {result}";
            events.Add(new ToolActivity(sessionId, Now, name, detail, failed ? ToolActivityStatus.Failed : ToolActivityStatus.Succeeded));
        }
    }

    private void TranslateResult(JsonObject message, List<ConversationEvent> events)
    {
        if (_pendingText is null && !_textInTurn && Text(message, "result") is { Length: > 0 } result)
            _pendingText = result;

        var finalText = _pendingText;
        _pendingText = null;
        var aborted = Text(message, "terminal_reason") == "aborted_streaming";
        if (message["is_error"] is JsonValue error && error.TryGetValue<bool>(out var isError) && isError && !aborted)
            events.Add(new AgentError(sessionId, Now, Text(message, "result") ?? $"O turno terminou com erro ({Text(message, "subtype")})."));

        TimeSpan? duration = message["duration_ms"] is JsonValue ms && ms.TryGetValue<double>(out var milliseconds)
            ? TimeSpan.FromMilliseconds(milliseconds)
            : null;
        decimal? cost = message["total_cost_usd"] is JsonValue usd && usd.TryGetValue<decimal>(out var dollars) ? dollars : null;
        events.Add(new TurnCompleted(sessionId, Now, duration, cost, finalText));
        _textInTurn = false;
        _tools.Clear();
    }

    private void FlushText(List<ConversationEvent> events)
    {
        if (_pendingText is null)
            return;

        events.Add(new AgentText(sessionId, Now, _pendingText, Final: false));
        _pendingText = null;
        _textInTurn = true;
    }

    private static IEnumerable<JsonObject> Content(JsonObject message) =>
        message["message"]?["content"] is JsonArray content ? content.OfType<JsonObject>() : [];

    private static string ResultText(JsonNode? content) => content switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonArray parts => string.Join('\n', parts.OfType<JsonObject>().Select(part => Text(part, "text") ?? part.ToJsonString())),
        null => string.Empty,
        _ => content.ToJsonString(),
    };

    /// <summary>Remove as notas que o CLI anexa ao resultado so para o modelo (ex.: <c>(file state is current ...)</c>).</summary>
    internal static string WithoutModelHints(string result) => ModelHint().Replace(result, string.Empty);

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*\(file state is current in your context[^)]*\)\s*$")]
    private static partial System.Text.RegularExpressions.Regex ModelHint();

    internal static string? Text(JsonObject node, string property) =>
        node[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private DateTimeOffset Now => timeProvider.GetUtcNow();
}

