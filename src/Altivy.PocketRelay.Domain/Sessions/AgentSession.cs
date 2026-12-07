namespace Altivy.PocketRelay.Domain.Sessions;

/// <summary>Quem conduz a sessao no momento: o Relay (pelo canal) ou o terminal.</summary>
internal enum SessionOwner
{
    Relay = 1,
    Terminal = 2,
}

internal enum SessionStatus
{
    Starting = 1,
    Idle = 2,
    Busy = 3,
    AwaitingUser = 4,
    Stopped = 5,
    Failed = 6,
}

/// <summary>Sessao de um agente conhecida pelo Relay.</summary>
/// <param name="Id">Identificador do Relay (32 hexadecimais).</param>
/// <param name="Agent">Nome do conector de agente configurado (ex.: <c>claude</c>).</param>
/// <param name="Folder">Pasta de trabalho no host.</param>
/// <param name="Owner">Dono atual: uma sessao tem um unico dono por vez.</param>
/// <param name="Status">Estado atual.</param>
/// <param name="AgentSessionId">Id da conversa no proprio agente (ex.: usado em <c>--resume</c>).</param>
/// <param name="CreatedAt">Criacao (UTC).</param>
/// <param name="UpdatedAt">Ultima alteracao (UTC).</param>
internal sealed record AgentSession(
    string Id,
    string Agent,
    string Folder,
    SessionOwner Owner,
    SessionStatus Status,
    string? AgentSessionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public const int ShortIdLength = 8;

    /// <summary>Id curto exibido no canal e aceito pelos comandos.</summary>
    public string ShortId => Id[..ShortIdLength];

    /// <summary>Nome da pasta da sessão (o repositório), usado para endereçar mensagens (<c>@api</c>).</summary>
    public string Repository => Path.GetFileName(Path.TrimEndingDirectorySeparator(Folder));

    /// <summary>Rótulo curto mostrado nos cartões: repositório, agente e id curto.</summary>
    public string Label => $"{Repository} · {Agent} · {ShortId}";

    /// <summary>
    /// Espelhamento de uma conversa conduzida também fora do Relay (ex.: chat do VS Code):
    /// <see langword="false"/> mostra no canal só os turnos iniciados pelo canal; <see langword="true"/>, todos.
    /// </summary>
    public bool MirrorAll { get; init; }

    public static AgentSession Create(string agent, string folder, DateTimeOffset now) =>
        new(Guid.NewGuid().ToString("N"), agent, folder, SessionOwner.Relay, SessionStatus.Starting, null, now, now);
}

/// <summary>Identidade de quem escreve num canal (ids do canal, nunca o nome exibido).</summary>
/// <param name="Channel">Nome do conector de canal configurado (ex.: <c>teams</c>).</param>
/// <param name="UserId">Id estavel do usuario no canal (ex.: object ID Entra no Teams).</param>
/// <param name="TenantId">Tenant ou workspace, quando o canal tiver.</param>
internal sealed record ChannelIdentity(string Channel, string UserId, string? TenantId = null);

/// <summary>Vinculo entre uma conversa do canal e a sessao ativa nela.</summary>
/// <param name="Channel">Nome do conector de canal.</param>
/// <param name="ConversationId">Conversa no canal (chat, thread ou chat do bot).</param>
/// <param name="SessionId">Sessao ativa nessa conversa.</param>
/// <param name="UpdatedAt">Ultima troca de sessao (UTC).</param>
internal sealed record ConversationBinding(string Channel, string ConversationId, string SessionId, DateTimeOffset UpdatedAt);
