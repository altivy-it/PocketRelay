using System.Text;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Application.Sessions;
using Altivy.PocketRelay.Domain.Interactions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Channels.Teams;

internal static class CardDataKeys
{
    public const string CorrelationToken = "correlationToken";
    public const string Decision = "decision";
}

/// <summary>Valores de <c>decision</c> nos botoes do cartao (os mesmos de <see cref="InteractionDecisions"/>).</summary>
internal static class CardDecisions
{
    public const string Accept = InteractionDecisions.Accept;
    public const string Decline = InteractionDecisions.Decline;
    public const string Cancel = InteractionDecisions.Cancel;
    public const string Approve = InteractionDecisions.Approve;
    public const string Deny = InteractionDecisions.Deny;
}

/// <summary>Valores de <c>relay.kind</c> no payload, usados pelo Workflow para escolher o ramo.</summary>
internal static class CardKinds
{
    /// <summary>Cartao com botoes; o Workflow publica e aguarda a resposta.</summary>
    public const string Interaction = "interaction";

    /// <summary>Cartao sem botoes (continuacao ou aviso); o Workflow so publica.</summary>
    public const string Info = "info";
}

/// <summary>Resultado da montagem.</summary>
/// <param name="Payload">Cartao com botoes, ou <see langword="null"/> quando o pedido nao pode ser publicado.</param>
internal sealed record CardBuildResult(JsonObject? Payload)
{
    /// <summary>Cartoes informativos com as partes anteriores do conteudo, enviados antes de <see cref="Payload"/>.</summary>
    public IReadOnlyList<JsonObject> Continuations { get; init; } = [];

    /// <summary>O conteudo nao cabe em <see cref="CardOptions.MaxCardBytes"/> e a continuacao esta desligada.</summary>
    public bool Oversized { get; init; }
}

/// <summary>Monta o envelope de webhook com Adaptive Card para o pedido pendente.</summary>
internal interface IAdaptiveCardBuilder
{
    /// <summary>Monta o cartao com o conteudo completo, entradas tipadas e a referencia opaca.</summary>
    /// <param name="interaction">Pedido pendente na fonte.</param>
    /// <param name="correlation">Referencia emitida para este cartao.</param>
    /// <returns>Payloads prontos para o Workflow, ou sem <see cref="CardBuildResult.Payload"/> quando o pedido nao pode ser respondido pelo Teams.</returns>
    CardBuildResult Build(PendingInteraction interaction, IssuedCorrelation correlation);

    /// <summary>Cartoes informativos para um evento da conversa; vazio quando o evento nao e um aviso.</summary>
    /// <param name="conversationEvent">Evento a publicar.</param>
    /// <returns>Partes na ordem de envio.</returns>
    IReadOnlyList<JsonObject> BuildNotice(Altivy.PocketRelay.Domain.Conversation.ConversationEvent conversationEvent);

    /// <summary>Cartao de composicao: campo de texto, Enviar e atalhos de comandos.</summary>
    /// <param name="token">Token aleatorio que identifica este cartao.</param>
    /// <param name="active">Sessao ativa da conversa, exibida no cartao.</param>
    /// <param name="expiresAt">Prazo da espera.</param>
    /// <param name="away">Modo ausente ligado, exibido no cartao.</param>
    /// <returns>Payload <c>relay.kind = interaction</c>.</returns>
    JsonObject BuildComposer(string token, Altivy.PocketRelay.Domain.Sessions.AgentSession? active, DateTimeOffset expiresAt, bool away = false);
}

internal sealed partial class AdaptiveCardBuilder(IOptions<RelayOptions> options, ISessionLabels? labels = null) : IAdaptiveCardBuilder
{
    private const string EmptyMessage = "(sem descrição)";

    // Reserva para o rotulo "(parte i de N)" e variacoes de tamanho entre as partes.
    private const int PartLabelReserve = 256;
    private const int MinimumChunkBytes = 1_000;

    private readonly CardOptions _cards = options.Value.Cards;

    public static bool CanPublish(PendingInteraction interaction) =>
        !interaction.RequiresExternalUrl
        && interaction.Questions.All(question =>
            question.Kind != QuestionKind.Unsupported
            && question.Id.Length > 0
            && !string.Equals(question.Id, CardDataKeys.CorrelationToken, StringComparison.Ordinal)
            && !string.Equals(question.Id, CardDataKeys.Decision, StringComparison.Ordinal));

    public CardBuildResult Build(PendingInteraction interaction, IssuedCorrelation correlation)
    {
        if (!CanPublish(interaction))
            return new CardBuildResult(null);

        var message = string.IsNullOrEmpty(interaction.Message) ? EmptyMessage : interaction.Message;
        var single = Interactive(interaction, correlation, message, part: 1, parts: 1);
        if (Size(single) <= _cards.MaxCardBytes)
            return new CardBuildResult(single);

        if (!_cards.Continuation)
            return new CardBuildResult(null) { Oversized = true };

        var overhead = Math.Max(
            Size(Interactive(interaction, correlation, string.Empty, part: 1, parts: 1)),
            Size(Info(interaction, string.Empty, part: 1, parts: 1)));
        var budget = _cards.MaxCardBytes - overhead - PartLabelReserve;
        if (budget < MinimumChunkBytes)
            return new CardBuildResult(null) { Oversized = true };

        var chunks = Split(message, budget);
        var parts = chunks.Count;
        var continuations = chunks.Take(parts - 1).Select((chunk, index) => Info(interaction, chunk, index + 1, parts)).ToList();
        var final = Interactive(interaction, correlation, chunks[^1], parts, parts);
        if (Size(final) > _cards.MaxCardBytes || continuations.Any(card => Size(card) > _cards.MaxCardBytes))
            return new CardBuildResult(null) { Oversized = true };

        return new CardBuildResult(final) { Continuations = continuations };
    }

    /// <summary>Tamanho do payload como enviado ao Workflow, em bytes UTF-8.</summary>
    internal static int Size(JsonObject payload) => Encoding.UTF8.GetByteCount(payload.ToJsonString());

    /// <summary>
    /// Divide o texto em partes cujo valor JSON (com escapes) cabe em <paramref name="budget"/> bytes,
    /// preferindo quebras de linha. A concatenacao das partes reproduz o texto original.
    /// </summary>
    internal static List<string> Split(string text, int budget)
    {
        var chunks = new List<string>();
        var current = new StringBuilder();
        foreach (var piece in Pieces(text, budget))
        {
            if (current.Length > 0 && JsonLength(string.Concat(current.ToString(), piece)) > budget)
            {
                chunks.Add(current.ToString());
                _ = current.Clear();
            }

            _ = current.Append(piece);
        }

        if (current.Length > 0 || chunks.Count == 0)
            chunks.Add(current.ToString());

        return chunks;
    }

    // Linhas (com o '\n'), e linhas longas demais cortadas por caracteres sem separar pares surrogate.
    private static IEnumerable<string> Pieces(string text, int budget)
    {
        var start = 0;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            var end = newline < 0 ? text.Length : newline + 1;
            var line = text[start..end];
            start = end;
            if (JsonLength(line) <= budget)
            {
                yield return line;
                continue;
            }

            var offset = 0;
            while (offset < line.Length)
            {
                var length = Math.Min(line.Length - offset, Math.Max(1, budget / 6));
                if (offset + length < line.Length && char.IsHighSurrogate(line[offset + length - 1]))
                    length--;

                yield return line.Substring(offset, length);
                offset += length;
            }
        }
    }

    private static int JsonLength(string text) => Encoding.UTF8.GetByteCount(JsonValue.Create(text).ToJsonString());

    private static JsonObject Interactive(PendingInteraction interaction, IssuedCorrelation correlation, string message, int part, int parts)
    {
        var body = Header(interaction, part, parts);
        body.Append(TextBlock(message, bold: false));
        foreach (var question in interaction.Questions)
            body.Append(BuildInput(question));

        body.Append(Note($"Expira em {correlation.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC. Respostas de outras pessoas são ignoradas."));
        return Envelope(Card(body, BuildActions(interaction.Kind, correlation.Token)), CardKinds.Interaction, part, parts);
    }

    private static JsonObject Info(PendingInteraction interaction, string message, int part, int parts)
    {
        var body = Header(interaction, part, parts);
        body.Append(TextBlock(message, bold: false));
        body.Append(Note("Continua no próximo cartão; os botões estão no último."));
        return Envelope(Card(body, []), CardKinds.Info, part, parts);
    }

    private static JsonArray Header(PendingInteraction interaction, int part, int parts)
    {
        var title = parts > 1 ? $"{interaction.Title} (parte {part} de {parts})" : interaction.Title;
        var body = new JsonArray(TextBlock(title, bold: true));
        if (part == 1 && interaction.Origin != InteractionOrigin.Unspecified)
            body.Append(OriginFacts(interaction.Origin));

        return body;
    }

    private static JsonObject Card(JsonArray body, JsonArray actions) => new()
    {
        ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
        ["type"] = "AdaptiveCard",
        ["version"] = "1.4",
        ["body"] = body,
        ["actions"] = actions,
    };

    private static JsonObject Envelope(JsonObject card, string kind, int part, int parts) => new()
    {
        ["type"] = "message",
        ["relay"] = new JsonObject { ["kind"] = kind, ["part"] = part, ["parts"] = parts },
        ["attachments"] = new JsonArray(new JsonObject
        {
            ["contentType"] = "application/vnd.microsoft.card.adaptive",
            ["contentUrl"] = null,
            ["content"] = card,
        }),
    };

    private static JsonArray BuildActions(InteractionKind kind, string token)
    {
        // Construtor com JsonNode[] em vez de expressão de coleção, que usaria Add<T> (incompatível com AOT).
        if (kind == InteractionKind.ToolConfirmation)
            return new JsonArray(Submit("Aprovar", token, CardDecisions.Approve), Submit("Recusar", token, CardDecisions.Deny));

        return new JsonArray(
            Submit("Enviar", token, CardDecisions.Accept),
            Submit("Recusar", token, CardDecisions.Decline),
            Submit("Cancelar", token, CardDecisions.Cancel));
    }

    private static JsonObject Submit(string title, string token, string decision) => new()
    {
        ["type"] = "Action.Submit",
        ["title"] = title,
        ["data"] = new JsonObject
        {
            [CardDataKeys.CorrelationToken] = token,
            [CardDataKeys.Decision] = decision,
        },
    };

    private static JsonObject TextBlock(string text, bool bold)
    {
        var block = new JsonObject { ["type"] = "TextBlock", ["text"] = text, ["wrap"] = true };
        if (bold)
        {
            block["weight"] = "Bolder";
            block["size"] = "Medium";
        }

        return block;
    }

    /// <summary>Interface, agente, sessao e pasta de origem, para saber de onde veio o pedido.</summary>
    internal static JsonObject OriginFacts(InteractionOrigin origin)
    {
        var facts = new JsonArray(
            Fact("Interface", origin.Interface),
            Fact("Agente", origin.Agent),
            Fact("Sessão", origin.Session));
        if (!string.IsNullOrEmpty(origin.Folder))
            facts.Append(Fact("Pasta", origin.Folder));

        return new JsonObject { ["type"] = "FactSet", ["facts"] = facts };
    }

    private static JsonObject Fact(string title, string value) => new() { ["title"] = title, ["value"] = value };

    private static JsonObject Note(string text) => new()
    {
        ["type"] = "TextBlock",
        ["text"] = text,
        ["wrap"] = true,
        ["isSubtle"] = true,
        ["size"] = "Small",
    };
}
