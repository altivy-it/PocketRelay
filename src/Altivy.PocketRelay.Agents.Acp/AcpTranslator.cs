using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Domain.Conversation;

namespace Altivy.PocketRelay.Agents.Acp;

/// <summary>
/// Traduz as notificações <c>session/update</c> do ACP para eventos de conversa, no mesmo formato
/// do conector do Claude Code: o texto (enviado em pedaços) é agregado por bloco e o último bloco
/// vai junto com o fim do turno; cada ferramenta vira um único aviso quando termina; a ferramenta
/// recusada pelo canal não gera aviso. Linhas de status do Copilot (<c>Info: ...</c>) não viram texto.
/// </summary>
internal sealed class AcpTranslator(string sessionId, TimeProvider timeProvider)
{
    private const string StatusPrefix = "Info: ";
    private readonly Dictionary<string, (string Title, JsonNode? Input, JsonNode? Content)> _tools = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _decisions = new(StringComparer.Ordinal);
    private readonly StringBuilder _text = new();

    /// <summary>Registra a decisão do canal para a ferramenta <paramref name="toolCallId"/>.</summary>
    public void RecordDecision(string toolCallId, bool approved) => _decisions[toolCallId] = approved;

    public IReadOnlyList<ConversationEvent> Translate(JsonObject update)
    {
        var events = new List<ConversationEvent>();
        switch (Text(update, "sessionUpdate"))
        {
            case "agent_message_chunk" when update["content"] is JsonObject content && Text(content, "type") == "text":
                var chunk = Text(content, "text") ?? string.Empty;
                if (!chunk.StartsWith(StatusPrefix, StringComparison.Ordinal))
                    _ = _text.Append(chunk);

                break;
            case "tool_call":
                FlushText(events);
                if (Text(update, "toolCallId") is { } id)
                    _tools[id] = (Text(update, "title") ?? "ferramenta", update["rawInput"]?.DeepClone(), update["content"]?.DeepClone());

                break;
            case "tool_call_update":
                TranslateToolUpdate(update, events);
                break;
            default:
                break;
        }

        return events;
    }

    /// <summary>Fim do turno (resposta de <c>session/prompt</c>): texto final, erro de parada e duração.</summary>
    public IReadOnlyList<ConversationEvent> Complete(string? stopReason, TimeSpan duration)
    {
        var events = new List<ConversationEvent>();
        var finalText = _text.Length == 0 ? null : _text.ToString().Trim();
        _ = _text.Clear();
        _tools.Clear();
        if (stopReason is not (null or "end_turn" or "cancelled"))
            events.Add(new AgentError(sessionId, Now, $"O agente encerrou o turno: {stopReason}."));

        events.Add(new TurnCompleted(sessionId, Now, duration, null, string.IsNullOrEmpty(finalText) ? null : finalText));
        return events;
    }

    private void TranslateToolUpdate(JsonObject update, List<ConversationEvent> events)
    {
        var status = Text(update, "status");
        if (status is not ("completed" or "failed") || Text(update, "toolCallId") is not { } id)
            return;

        var (title, input, content) = _tools.Remove(id, out var known) ? known : ("ferramenta", null, null);
        var decided = _decisions.TryRemove(id, out var approved);
        if (decided && !approved)
            return;

        var result = ContentText(update["content"] ?? content);
        var detail = decided || input is null
            ? result
            : result.Length == 0 ? JsonText.Pretty(input) : $"{JsonText.Pretty(input)}\n\n→ {result}";
        events.Add(new ToolActivity(sessionId, Now, Text(update, "title") ?? title, detail,
            status == "completed" ? ToolActivityStatus.Succeeded : ToolActivityStatus.Failed));
    }

    private void FlushText(List<ConversationEvent> events)
    {
        var text = _text.ToString().Trim();
        _ = _text.Clear();
        if (text.Length > 0)
            events.Add(new AgentText(sessionId, Now, text, Final: false));
    }

    /// <summary>Conteúdo de ferramenta legível: diffs (caminho, antes e depois) e textos.</summary>
    internal static string ContentText(JsonNode? content)
    {
        if (content is not JsonArray items)
            return string.Empty;

        var builder = new StringBuilder();
        foreach (var item in items.OfType<JsonObject>())
        {
            switch (Text(item, "type"))
            {
                case "diff":
                    _ = builder.Append(Text(item, "path")).Append('\n');
                    if (Text(item, "oldText") is { Length: > 0 } before)
                        _ = builder.Append("--- antes\n").Append(before).Append('\n');

                    _ = builder.Append("+++ depois\n").Append(Text(item, "newText")).Append('\n');
                    break;
                case "content" when item["content"] is JsonObject inner && Text(inner, "text") is { } text:
                    _ = builder.Append(text).Append('\n');
                    break;
                default:
                    break;
            }
        }

        return builder.ToString().TrimEnd();
    }

    internal static string? Text(JsonObject node, string property) =>
        node[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private DateTimeOffset Now => timeProvider.GetUtcNow();
}
