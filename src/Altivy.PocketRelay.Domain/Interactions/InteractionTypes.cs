using System.Text.Json.Nodes;

namespace Altivy.PocketRelay.Domain.Interactions;

/// <summary>De onde veio o pedido, exibido no cartao e usado na correlacao.</summary>
/// <param name="Source">Nome da fonte configurada (ex.: <c>vscode</c>, <c>claude-tmux</c>).</param>
/// <param name="Agent">Agente que fez o pedido (ex.: <c>copilot</c>, <c>claude-code</c>).</param>
/// <param name="Interface">Interface em uso (ex.: <c>VS Code</c>, <c>terminal</c>).</param>
/// <param name="Session">Sessao do agente na fonte (chat AHP, sessao tmux, id da sessao do CLI).</param>
/// <param name="Folder">Pasta de trabalho, quando conhecida.</param>
internal sealed record InteractionOrigin(string Source, string Agent, string Interface, string Session, string? Folder = null)
{
    public static InteractionOrigin Unspecified { get; } = new("unspecified", "unspecified", "unspecified", "unspecified");
}

/// <summary>Decisoes possiveis num cartao, independentes do protocolo da fonte.</summary>
internal static class InteractionDecisions
{
    public const string Accept = "accept";
    public const string Decline = "decline";
    public const string Cancel = "cancel";
    public const string Approve = "approve";
    public const string Deny = "deny";
}

/// <summary>Resposta validada do Teams, neutra em relacao ao protocolo da fonte.</summary>
/// <param name="Decision">Uma das <see cref="InteractionDecisions"/>.</param>
/// <param name="Answers">Respostas tipadas por pergunta, presentes somente em <see cref="InteractionDecisions.Accept"/>.</param>
internal sealed record InteractionAnswer(string Decision, JsonObject? Answers);

/// <summary>Resultado da entrega da resposta a fonte.</summary>
internal enum DispatchStatus
{
    Accepted = 1,
    Rejected = 2,
    Unconfirmed = 3,
    Unavailable = 4,
}
