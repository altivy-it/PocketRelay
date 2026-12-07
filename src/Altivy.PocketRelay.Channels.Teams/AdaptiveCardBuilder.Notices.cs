using System.Globalization;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Channels.Teams;

internal sealed partial class AdaptiveCardBuilder
{
    /// <summary>
    /// Cartoes informativos (<c>relay.kind = info</c>) para um evento da conversa, com o texto completo
    /// dividido em partes numeradas quando necessario. Vazio quando o evento nao e um aviso.
    /// </summary>
    public IReadOnlyList<JsonObject> BuildNotice(ConversationEvent conversationEvent)
    {
        if (Describe(conversationEvent) is not ({ } title, { } text))
            return [];

        var session = conversationEvent.SessionId.Length == 0 || conversationEvent is TerminalNotice
            ? ShortId(conversationEvent.SessionId)
            : labels?.Describe(conversationEvent.SessionId) ?? ShortId(conversationEvent.SessionId);
        var footer = Footer(conversationEvent);
        var overhead = Size(Notice(title, session, string.Empty, footer, part: 1, parts: 1));
        var budget = Math.Max(MinimumChunkBytes, _cards.MaxCardBytes - overhead - PartLabelReserve);
        var chunks = Split(text.Length == 0 ? EmptyMessage : text, budget);
        return [.. chunks.Select((chunk, index) => Notice(title, session, chunk, index == chunks.Count - 1 ? footer : null, index + 1, chunks.Count))];
    }

    private static string ShortId(string sessionId) =>
        sessionId.Length > AgentSession.ShortIdLength ? sessionId[..AgentSession.ShortIdLength] : sessionId;

    /// <summary>Rodape do ultimo cartao: duracao e custo quando a resposta final vem junto com o fim do turno.</summary>
    internal static string? Footer(ConversationEvent conversationEvent) =>
        conversationEvent is TurnCompleted { FinalText: { Length: > 0 } } turn ? $"Turno concluído{TurnFigures(turn, " · ")}" : null;

    internal static (string? Title, string? Text) Describe(ConversationEvent conversationEvent) => conversationEvent switch
    {
        AgentText text => ("Resposta do agente", text.Text),
        ToolActivity tool => ($"Ferramenta {tool.ToolName}: {Status(tool.Status)}", tool.Detail),
        TurnCompleted { FinalText: { Length: > 0 } final } => ("Resposta do agente", final),
        TurnCompleted turn => ("Turno concluído", $"O agente terminou o turno{TurnFigures(turn, ": ")}."),
        SessionStateChanged state => ("Sessão", $"{state.Status} ({(state.Owner == SessionOwner.Terminal ? "com o terminal" : "com o Relay")})"),
        AgentError error => ("Erro do agente", error.Message),
        RelayNotice notice => ("Pocket Relay", notice.Text),
        TerminalNotice terminal => (terminal.Title, terminal.Text),
        _ => (null, null),
    };

    private static string Status(ToolActivityStatus status) => status switch
    {
        ToolActivityStatus.Started => "em execução",
        ToolActivityStatus.Succeeded => "concluída",
        _ => "falhou",
    };

    /// <summary>Duracao e custo do turno, precedidos de <paramref name="separator"/>; vazio quando o agente nao informa.</summary>
    private static string TurnFigures(TurnCompleted turn, string separator)
    {
        var parts = new List<string>();
        if (turn.Duration is { } duration)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{duration.TotalSeconds:0.#} s"));

        if (turn.CostUsd is { } cost)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"US$ {cost:0.####}"));

        return parts.Count == 0 ? string.Empty : separator + string.Join(" · ", parts);
    }

    private static JsonObject Notice(string title, string session, string text, string? footer, int part, int parts)
    {
        var body = new JsonArray(TextBlock(parts > 1 ? $"{title} (parte {part} de {parts})" : title, bold: true));
        if (part == 1 && session.Length > 0)
            body.Append(new JsonObject { ["type"] = "FactSet", ["facts"] = new JsonArray(Fact("Sessão", session)) });

        body.Append(TextBlock(text, bold: false));
        if (footer is not null)
            body.Append(Note(footer));

        return Envelope(Card(body, []), CardKinds.Info, part, parts);
    }
}
