namespace Altivy.PocketRelay.Domain.Interactions;

internal enum InteractionKind
{
    InputRequest = 1,
    ToolConfirmation = 2,
}

internal enum QuestionKind
{
    Unsupported = 0,
    Text = 1,
    Numeric = 2,
    WholeNumber = 3,
    Toggle = 4,
    SingleChoice = 5,
    MultiChoice = 6,
}

internal sealed record QuestionOption(string Id, string Label);

internal sealed record InteractionQuestion(
    string Id,
    QuestionKind Kind,
    string? Title,
    string Message,
    bool Required,
    IReadOnlyList<QuestionOption> Options,
    double? Min,
    double? Max);

/// <summary>
/// Pedido ainda pendente numa fonte: pergunta estruturada (<see cref="InteractionKind.InputRequest"/>)
/// ou confirmacao de ferramenta (<see cref="InteractionKind.ToolConfirmation"/>).
/// </summary>
internal sealed record PendingInteraction(
    InteractionKind Kind,
    string Id,
    string? TurnId,
    string Title,
    string Message,
    IReadOnlyList<InteractionQuestion> Questions,
    bool RequiresExternalUrl)
{
    /// <summary>Chave unica dentro da fonte.</summary>
    public string Key => $"{Kind}:{Id}";

    /// <summary>Fonte, agente, interface, sessao e pasta de onde veio o pedido.</summary>
    public InteractionOrigin Origin { get; init; } = InteractionOrigin.Unspecified;
}

/// <summary>Resultados internos do contrato de resposta (contracts/interactions.md).</summary>
internal enum InteractionOutcome
{
    Accepted = 1,
    Duplicate = 2,
    Forbidden = 3,
    Expired = 4,
    StaleContext = 5,
    RuntimeRequestGone = 6,
    DeliveryUnavailable = 7,
    Invalid = 8,
    Unsupported = 9,
    Unconfirmed = 10,
    DryRun = 11,
}
