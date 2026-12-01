using System.Text.Json.Serialization;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Domain.Conversation;

/// <summary>
/// Evento neutro da conversa entre o usuario (canal) e o agente. Conectores de agente e de canal
/// traduzem de e para estes eventos; o nucleo nao conhece Teams, AHP ou stream-json.
/// </summary>
/// <param name="SessionId">Sessao do Relay a que o evento pertence.</param>
/// <param name="At">Momento do evento (UTC).</param>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(UserMessage), "user-message")]
[JsonDerivedType(typeof(AgentText), "agent-text")]
[JsonDerivedType(typeof(ToolActivity), "tool-activity")]
[JsonDerivedType(typeof(PermissionRequest), "permission-request")]
[JsonDerivedType(typeof(Question), "question")]
[JsonDerivedType(typeof(TurnCompleted), "turn-completed")]
[JsonDerivedType(typeof(SessionStateChanged), "session-state")]
[JsonDerivedType(typeof(AgentError), "agent-error")]
[JsonDerivedType(typeof(RelayNotice), "relay-notice")]
[JsonDerivedType(typeof(TerminalNotice), "terminal-notice")]
internal abstract record ConversationEvent(string SessionId, DateTimeOffset At);

/// <summary>Mensagem digitada pelo usuario no canal, destinada ao agente.</summary>
/// <param name="SessionId">Sessao do Relay.</param>
/// <param name="At">Momento do evento (UTC).</param>
/// <param name="Text">Texto completo da mensagem.</param>
/// <param name="Sender">Identidade do remetente no canal (ja autorizada).</param>
internal sealed record UserMessage(string SessionId, DateTimeOffset At, string Text, ChannelIdentity Sender)
    : ConversationEvent(SessionId, At);

/// <summary>Texto produzido pelo agente, agregado em blocos (nao por token).</summary>
/// <param name="SessionId">Sessao do Relay.</param>
/// <param name="At">Momento do evento (UTC).</param>
/// <param name="Text">Bloco de texto.</param>
/// <param name="Final">Indica o ultimo bloco da resposta do turno.</param>
internal sealed record AgentText(string SessionId, DateTimeOffset At, string Text, bool Final)
    : ConversationEvent(SessionId, At);

internal enum ToolActivityStatus
{
    Started = 1,
    Succeeded = 2,
    Failed = 3,
}

/// <summary>Uso de ferramenta pelo agente (ex.: comando executado e seu resultado).</summary>
/// <param name="SessionId">Sessao do Relay.</param>
/// <param name="At">Momento do evento (UTC).</param>
/// <param name="ToolName">Ferramenta usada.</param>
/// <param name="Detail">Entrada ou resultado completo da ferramenta.</param>
/// <param name="Status">Etapa da execucao.</param>
internal sealed record ToolActivity(string SessionId, DateTimeOffset At, string ToolName, string Detail, ToolActivityStatus Status)
    : ConversationEvent(SessionId, At);

/// <summary>Pedido de permissao que aguarda Aprovar/Recusar no canal.</summary>
internal sealed record PermissionRequest(string SessionId, DateTimeOffset At, PendingInteraction Interaction)
    : ConversationEvent(SessionId, At);

/// <summary>Pergunta estruturada que aguarda resposta no canal.</summary>
internal sealed record Question(string SessionId, DateTimeOffset At, PendingInteraction Interaction)
    : ConversationEvent(SessionId, At);

/// <summary>Fim do turno do agente.</summary>
/// <param name="SessionId">Sessao do Relay.</param>
/// <param name="At">Momento do evento (UTC).</param>
/// <param name="Duration">Duracao do turno, quando informada pelo agente.</param>
/// <param name="CostUsd">Custo do turno em dolares, quando informado.</param>
/// <param name="FinalText">Ultimo bloco de texto do turno, entregue junto com o fim do turno (uma mensagem so).</param>
internal sealed record TurnCompleted(string SessionId, DateTimeOffset At, TimeSpan? Duration, decimal? CostUsd, string? FinalText = null)
    : ConversationEvent(SessionId, At);

/// <summary>Mudanca de estado da sessao (criada, ocupada, com o terminal, encerrada...).</summary>
internal sealed record SessionStateChanged(string SessionId, DateTimeOffset At, SessionStatus Status, SessionOwner Owner)
    : ConversationEvent(SessionId, At);

/// <summary>Falha do agente ou do conector, exibida ao usuario.</summary>
internal sealed record AgentError(string SessionId, DateTimeOffset At, string Message)
    : ConversationEvent(SessionId, At);

/// <summary>Mensagem do proprio Relay ao usuario (resposta a comandos, avisos de sessao).</summary>
/// <param name="SessionId">Sessao relacionada, ou vazio quando nao houver.</param>
/// <param name="At">Momento do evento (UTC).</param>
/// <param name="Text">Texto completo.</param>
internal sealed record RelayNotice(string SessionId, DateTimeOffset At, string Text)
    : ConversationEvent(SessionId, At);

/// <summary>
/// Aviso de uma sessão do agente aberta fora do Relay (terminal ou <c>--bg</c>), recebido pelos
/// hooks. Não há vínculo conversa↔sessão: vai para a conversa principal do canal padrão.
/// </summary>
/// <param name="SessionId">Id da sessão no agente (o curto aparece no cartão).</param>
/// <param name="At">Momento do evento (UTC).</param>
/// <param name="Title">Título do aviso.</param>
/// <param name="Text">Texto completo.</param>
internal sealed record TerminalNotice(string SessionId, DateTimeOffset At, string Title, string Text)
    : ConversationEvent(SessionId, At);
