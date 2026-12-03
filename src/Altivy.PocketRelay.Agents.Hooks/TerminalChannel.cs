using System.Text.Json.Nodes;

namespace Altivy.PocketRelay.Agents.Hooks;

/// <summary>
/// Uma sessão do Claude Code aberta no terminal com o channel do Pocket Relay: a conexão do
/// <c>pocket-relay-hook channel</c> e o vínculo, quando houver, com uma sessão do Relay (<c>/conectar</c>).
/// </summary>
/// <param name="agentSessionId">Id da sessão no Claude Code.</param>
/// <param name="folder">Pasta da sessão.</param>
/// <param name="openedAt">Quando o channel se conectou.</param>
/// <param name="write">Envia uma linha JSON ao servidor de channel.</param>
internal sealed class TerminalChannel(string agentSessionId, string folder, DateTimeOffset openedAt, Func<JsonObject, CancellationToken, Task> write)
{
    private readonly Lock _gate = new();
    private string? _relaySessionId;
    private bool _mirrorAll;
    private bool _channelTurn;
    private bool _replied;

    public string AgentSessionId { get; } = agentSessionId;

    public string Folder { get; } = folder;

    public DateTimeOffset OpenedAt { get; } = openedAt;

    /// <summary>Sessão do Relay que conduz esta sessão do terminal, ou <see langword="null"/>.</summary>
    public string? RelaySessionId
    {
        get
        {
            lock (_gate)
                return _relaySessionId;
        }
    }

    public bool MirrorAll
    {
        get
        {
            lock (_gate)
                return _mirrorAll;
        }

        set
        {
            lock (_gate)
                _mirrorAll = value;
        }
    }

    public void Attach(string relaySessionId, bool mirrorAll)
    {
        lock (_gate)
            (_relaySessionId, _mirrorAll) = (relaySessionId, mirrorAll);
    }

    /// <summary>Solta o vínculo se ainda for desta sessão do Relay.</summary>
    public bool Detach(string relaySessionId)
    {
        lock (_gate)
        {
            if (_relaySessionId != relaySessionId)
                return false;

            (_relaySessionId, _channelTurn, _replied) = (null, false, false);
            return true;
        }
    }

    /// <summary>Uma mensagem do canal começou um turno.</summary>
    public void StartChannelTurn()
    {
        lock (_gate)
            (_channelTurn, _replied) = (true, false);
    }

    public void MarkReplied()
    {
        lock (_gate)
            _replied = true;
    }

    /// <summary>Fim do turno: se ele veio do canal e se a ferramenta <c>reply</c> já respondeu.</summary>
    public (bool ChannelTurn, bool Replied) CompleteTurn()
    {
        lock (_gate)
        {
            var result = (_channelTurn, _replied);
            (_channelTurn, _replied) = (false, false);
            return result;
        }
    }

    public Task SendAsync(JsonObject line, CancellationToken cancellationToken) => write(line, cancellationToken);

    /// <summary>Id curto exibido no canal.</summary>
    public string ShortId => AgentSessionId.Length > 8 ? AgentSessionId[..8] : AgentSessionId;
}
