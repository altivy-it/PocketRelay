using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Application.Sessions;

/// <summary>Persistencia das sessoes e dos vinculos conversa-sessao, recuperados apos reinicio.</summary>
internal interface ISessionStore
{
    /// <summary>Cria ou atualiza a sessao pelo <see cref="AgentSession.Id"/>.</summary>
    Task SaveAsync(AgentSession session, CancellationToken cancellationToken);

    Task<AgentSession?> GetAsync(string id, CancellationToken cancellationToken);

    /// <summary>Localiza pelo id completo ou pelo prefixo (id curto); <see langword="null"/> se nao houver ou for ambiguo.</summary>
    Task<AgentSession?> FindAsync(string idOrPrefix, CancellationToken cancellationToken);

    /// <summary>Sessoes mais recentes primeiro.</summary>
    Task<IReadOnlyList<AgentSession>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Define a sessao ativa de uma conversa, substituindo a anterior.</summary>
    Task BindAsync(ConversationBinding binding, CancellationToken cancellationToken);

    Task<ConversationBinding?> GetBindingAsync(string channel, string conversationId, CancellationToken cancellationToken);

    /// <summary>Conversas em que a sessao esta ativa, para entregar os eventos dela.</summary>
    Task<IReadOnlyList<ConversationBinding>> GetBindingsAsync(string sessionId, CancellationToken cancellationToken);
}
