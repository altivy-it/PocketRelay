using System.Diagnostics.CodeAnalysis;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Application.Agents;

/// <summary>O que um conector de agente sabe fazer; o nucleo so usa o que for declarado.</summary>
[Flags]
internal enum AgentCapabilities
{
    None = 0,

    /// <summary>Pedidos de permissao de ferramenta respondidos pelo canal.</summary>
    Approvals = 1,

    /// <summary>Perguntas estruturadas respondidas pelo canal.</summary>
    Questions = 2,

    /// <summary>Criar, retomar e conduzir sessoes com mensagens livres.</summary>
    Conversation = 4,

    /// <summary>Avisos (fim de turno, aguardando usuario) sem resposta.</summary>
    Notifications = 8,
}

/// <summary>Conector de agente (Agent Host, Claude Code, ACP, hooks...), configurado em <c>Relay:Sources</c>.</summary>
internal interface IAgentConnector
{
    /// <summary>Nome unico; corresponde a <see cref="InteractionOrigin.Source"/>.</summary>
    string Name { get; }

    /// <summary>Tipo do conector (ex.: <c>agent-host</c>, <c>claude-code</c>).</summary>
    string Type { get; }

    AgentCapabilities Capabilities { get; }
}

/// <summary>
/// Agente cujos pedidos pendentes (permissao, pergunta) sao respondidos pelo canal. A fonte continua
/// dona do pedido: informa se ele ainda esta pendente e traduz a resposta neutra para o formato do agente.
/// </summary>
internal interface IInteractionSource : IAgentConnector
{
    bool IsPending(PendingInteraction interaction);

    /// <summary>Entrega a resposta ao pedido original e aguarda a confirmacao da fonte.</summary>
    /// <param name="interaction">Pedido respondido.</param>
    /// <param name="answer">Resposta validada.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    /// <returns><see cref="DispatchStatus.Accepted"/> somente quando a fonte confirmar.</returns>
    Task<DispatchStatus> ResolveAsync(PendingInteraction interaction, InteractionAnswer answer, CancellationToken cancellationToken);
}

/// <summary>Pedido de inicio de sessao; o registro da sessao pertence ao Relay.</summary>
/// <param name="SessionId">Sessao do Relay (<see cref="AgentSession.Id"/>) usada nos eventos publicados.</param>
/// <param name="Folder">Pasta de trabalho no host.</param>
/// <param name="Resume">Id da conversa no agente a retomar (ex.: <c>--resume</c>), ou <see langword="null"/> para nova.</param>
/// <param name="MirrorAll">Espelhamento inicial (<see cref="AgentSession.MirrorAll"/>), usado por <see cref="IAttachableAgent"/>.</param>
internal sealed record StartSessionRequest(string SessionId, string Folder, string? Resume = null, bool MirrorAll = false);

/// <summary>Conversa existente num agente que o Relay pode conduzir (ex.: chat do VS Code).</summary>
/// <param name="Id">Id completo da conversa no agente (vai em <see cref="AgentSession.AgentSessionId"/>).</param>
/// <param name="Title">Título exibido no canal.</param>
/// <param name="Folder">Pasta de trabalho da conversa, quando informada pelo agente.</param>
internal sealed record AgentConversation(string Id, string Title, string? Folder)
{
    /// <summary>Id curto exibido no canal: os 8 primeiros caracteres depois do último <c>/</c>.</summary>
    public string ShortId
    {
        get
        {
            var local = Id[(Id.LastIndexOf('/') + 1)..];
            return local.Length > AgentSession.ShortIdLength ? local[..AgentSession.ShortIdLength] : local;
        }
    }
}

/// <summary>
/// Agente que não cria conversas: o Relay se conecta a uma conversa que já existe nele (por
/// <see cref="StartSessionRequest.Resume"/>), que também continua sendo usada fora do Relay.
/// </summary>
internal interface IAttachableAgent : IConversationalAgent
{
    /// <summary>Conversas existentes, mais recentes primeiro.</summary>
    Task<IReadOnlyList<AgentConversation>> ListConversationsAsync(CancellationToken cancellationToken);

    /// <summary>Troca o espelhamento da sessão em andamento (turnos do canal ou todos).</summary>
    void SetMirror(AgentSession session, bool mirrorAll);

    /// <summary>Linha do <c>/status</c> sobre como este agente conversa (ex.: modo das sessões do terminal), ou <see langword="null"/>.</summary>
    ValueTask<string?> DescribeAsync(CancellationToken cancellationToken) => ValueTask.FromResult<string?>(null);

    /// <summary>O que dizer quando <see cref="ListConversationsAsync"/> não traz nada (motivo e o que fazer), ou <see langword="null"/>.</summary>
    ValueTask<string?> EmptyListHintAsync(CancellationToken cancellationToken) => ValueTask.FromResult<string?>(null);
}

/// <summary>
/// O agente não pode fazer o que foi pedido agora; <see cref="Exception.Message"/> é mostrada ao usuário
/// no canal (texto curto, sem dados internos).
/// </summary>
internal sealed class AgentUnavailableException : InvalidOperationException
{
    public AgentUnavailableException()
    {
    }

    public AgentUnavailableException(string message)
        : base(message)
    {
    }

    public AgentUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Agente que o Relay conduz como uma sessao remota: mensagens livres de entrada e eventos de conversa
/// publicados no <see cref="Altivy.PocketRelay.Application.Conversation.IConversationBus"/>.
/// </summary>
internal interface IConversationalAgent : IAgentConnector
{
    /// <summary>Inicia (ou retoma) a sessao e devolve o id da conversa no agente (<see cref="AgentSession.AgentSessionId"/>), quando conhecido.</summary>
    Task<string?> StartAsync(StartSessionRequest request, CancellationToken cancellationToken);

    /// <summary>Envia a mensagem do usuario a sessao em andamento.</summary>
    Task SendAsync(AgentSession session, UserMessage message, CancellationToken cancellationToken);

    /// <summary>Interrompe o turno em andamento sem encerrar a sessao.</summary>
    Task InterruptAsync(AgentSession session, CancellationToken cancellationToken);

    /// <summary>Encerra o processo da sessao; a conversa continua retomavel pelo agente.</summary>
    Task StopAsync(AgentSession session, CancellationToken cancellationToken);

    /// <summary>Comando que continua a conversa no terminal (devolvido por <c>/terminal</c>).</summary>
    string TerminalCommand(AgentSession session);
}

/// <summary>Montagem de comandos de shell exibidos ao usuario.</summary>
internal static class ShellText
{
    /// <summary>Aspas simples quando o valor tem espaco ou caracteres especiais do shell.</summary>
    public static string Quote(string value) =>
        value.Length > 0 && value.All(character => char.IsAsciiLetterOrDigit(character) || "/._-~+:@=,".Contains(character))
            ? value
            : $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'";
}

/// <summary>Localiza conectores de agente pelo nome e pela capacidade.</summary>
internal interface IAgentCatalog
{
    IReadOnlyList<IAgentConnector> All { get; }

    bool TryGet<TConnector>(string name, [NotNullWhen(true)] out TConnector? connector)
        where TConnector : class, IAgentConnector;
}

internal sealed class AgentCatalog(IEnumerable<IAgentConnector> connectors) : IAgentCatalog
{
    private readonly Dictionary<string, IAgentConnector> _byName = connectors.ToDictionary(connector => connector.Name, StringComparer.Ordinal);

    public IReadOnlyList<IAgentConnector> All => [.. _byName.Values];

    public bool TryGet<TConnector>(string name, [NotNullWhen(true)] out TConnector? connector)
        where TConnector : class, IAgentConnector
    {
        connector = _byName.TryGetValue(name, out var found) ? found as TConnector : null;
        return connector is not null;
    }
}
