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

    /// <summary>
    /// Define a sessao ativa de uma conversa, substituindo a anterior. A conversa passa a acompanhar a
    /// sessao: continua recebendo os eventos dela mesmo depois que outra sessao ficar ativa.
    /// </summary>
    Task BindAsync(ConversationBinding binding, CancellationToken cancellationToken);

    /// <summary>A conversa passa a acompanhar a sessão sem torná-la ativa.</summary>
    Task FollowAsync(ConversationBinding binding, CancellationToken cancellationToken);

    Task<ConversationBinding?> GetBindingAsync(string channel, string conversationId, CancellationToken cancellationToken);

    /// <summary>Conversas que acompanham a sessao (ativa ou nao nelas), para entregar os eventos dela.</summary>
    Task<IReadOnlyList<ConversationBinding>> GetBindingsAsync(string sessionId, CancellationToken cancellationToken);

    /// <summary>Ids das sessoes acompanhadas por uma conversa, a mais recente primeiro.</summary>
    Task<IReadOnlyList<string>> GetFollowedAsync(string channel, string conversationId, CancellationToken cancellationToken);

    /// <summary>Remove a sessão com os vínculos e acompanhamentos dela; <see langword="false"/> se não existia.</summary>
    Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken);
}

/// <summary>Rótulo das sessões para os cartões dos canais (<see cref="AgentSession.Label"/>).</summary>
internal interface ISessionLabels
{
    /// <summary>Rótulo da sessão, ou o id curto quando ela não é conhecida.</summary>
    string Describe(string sessionId);
}
