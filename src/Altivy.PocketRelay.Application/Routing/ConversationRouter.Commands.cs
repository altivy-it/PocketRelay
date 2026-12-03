using System.Globalization;
using System.Text;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Application.Routing;

internal sealed partial class ConversationRouter
{
    internal const string HelpText = """
        Comandos do Pocket Relay:
        /nova <pasta> [agente]  cria uma sessão (pasta relativa parte da primeira pasta permitida)
        /chats [agente]         lista os chats do VS Code e as sessões do terminal abertas com o channel
        /conectar <chat> [agente] [teams|tudo]  conduz pelo canal um chat do VS Code ou uma sessão do terminal
        /espelho [teams|tudo]   mostra no canal só os turnos enviados daqui (teams) ou todos (tudo)
        /sessoes                lista as sessões (* = ativa nesta conversa)
        /usar <id>              escolhe a sessão ativa desta conversa
        /status                 mostra a sessão ativa e o modo das sessões do terminal
        /parar                  interrompe o turno em andamento
        /terminal               passa a sessão para o terminal e mostra o comando
        /retomar [id]           traz a sessão de volta do terminal
        /encerrar               encerra a sessão (pode ser retomada depois)
        /ausente                envia ao canal avisos e aprovações das sessões abertas no terminal
        /presente               volta a tratar as sessões do terminal só no terminal
        /parear <código>        autoriza esta identidade com o código gerado por --pair no host
        /identidades            lista as identidades autorizadas
        /esquecer <id>          remove uma identidade pareada
        /novo-cartao            publica um cartão de composição novo no fim da conversa
        /ajuda                  mostra esta ajuda
        Qualquer outro texto vai para o agente da sessão ativa; use // para enviar um texto que começa com /.
        """;

    private Task ExecuteAsync(RelayCommand command, ChannelInput input, CancellationToken cancellationToken) => command.Kind switch
    {
        CommandKind.New => NewAsync(command, input, cancellationToken),
        CommandKind.Sessions => ListAsync(input, cancellationToken),
        CommandKind.Use => UseAsync(command, input, cancellationToken),
        CommandKind.Status => StatusAsync(input, cancellationToken),
        CommandKind.Stop => InterruptAsync(input, cancellationToken),
        CommandKind.Terminal => HandOffAsync(input, cancellationToken),
        CommandKind.Resume => ResumeAsync(command, input, cancellationToken),
        CommandKind.End => EndAsync(input, cancellationToken),
        CommandKind.Help => ReplyAsync(input, HelpText, string.Empty, cancellationToken),
        CommandKind.Away => SetPresenceAsync(input, away: true, cancellationToken),
        CommandKind.Present => SetPresenceAsync(input, away: false, cancellationToken),
        CommandKind.Pair => ReplyAsync(input, "Esta identidade já está autorizada.", string.Empty, cancellationToken),
        CommandKind.Identities => ListIdentitiesAsync(input, cancellationToken),
        CommandKind.Forget => ForgetAsync(command, input, cancellationToken),
        // O comando chega pelo próprio cartão de composição, que fica respondido; o próximo é
        // publicado no fim da conversa. Sem cartão visível, use --novo-cartao no host.
        CommandKind.Chats => ListChatsAsync(command, input, cancellationToken),
        CommandKind.Attach => AttachAsync(command, input, cancellationToken),
        CommandKind.Mirror => MirrorAsync(command, input, cancellationToken),
        CommandKind.NewCard => ReplyAsync(input, "Um cartão de composição novo chega em instantes no fim da conversa; o anterior deixa de valer.", string.Empty, cancellationToken),
        _ => ReplyAsync(input, $"Comando desconhecido: {command.Name}. Use /ajuda.", string.Empty, cancellationToken),
    };

    private async Task NewAsync(RelayCommand command, ChannelInput input, CancellationToken cancellationToken)
    {
        if (command.Arguments.Count == 0)
        {
            await ReplyAsync(input, "Uso: /nova <pasta> [agente]", string.Empty, cancellationToken);
            return;
        }

        if (ResolveFolder(command.Arguments[0]) is not { } folder)
        {
            var roots = string.Join(", ", _sessions.EffectiveRoots());
            await ReplyAsync(input, $"Pasta inexistente ou fora das pastas permitidas ({roots}): {command.Arguments[0]}", string.Empty, cancellationToken);
            return;
        }

        var requested = command.Arguments.Count > 1 ? command.Arguments[1] : _sessions.DefaultAgent;
        if (FindConversationalAgent(requested) is not { } agent)
        {
            var reason = requested.Length == 0
                ? "Nenhum agente conversacional habilitado."
                : $"Agente '{requested}' não encontrado ou sem suporte a conversa.";
            await ReplyAsync(input, reason, string.Empty, cancellationToken);
            return;
        }

        if (agent is IAttachableAgent)
        {
            await ReplyAsync(input, $"O agente '{agent.Name}' conduz chats que já existem: use /chats {agent.Name} e /conectar <chat>.", string.Empty, cancellationToken);
            return;
        }

        var session = AgentSession.Create(agent.Name, folder, Now);
        await store.SaveAsync(session, cancellationToken);
        await BindAsync(input, session, cancellationToken);
        if (await StartAgentAsync(input, agent, session, resume: null, cancellationToken) is { } started)
            await ReplyAsync(input, $"Sessão {started.ShortId} criada com {agent.Name} em {folder}.", started.Id, cancellationToken);
    }

    private async Task ListAsync(ChannelInput input, CancellationToken cancellationToken)
    {
        var sessions = await store.ListAsync(cancellationToken);
        if (sessions.Count == 0)
        {
            await ReplyAsync(input, "Nenhuma sessão. Use /nova <pasta>.", string.Empty, cancellationToken);
            return;
        }

        var active = (await store.GetBindingAsync(input.Channel, input.ConversationId, cancellationToken))?.SessionId;
        var text = new StringBuilder("Sessões (mais recentes primeiro):");
        foreach (var session in sessions)
        {
            var marker = session.Id == active ? "*" : "-";
            _ = text.Append('\n').Append(marker).Append(' ').Append(Describe(session));
        }

        await ReplyAsync(input, text.ToString(), active ?? string.Empty, cancellationToken);
    }

    private async Task UseAsync(RelayCommand command, ChannelInput input, CancellationToken cancellationToken)
    {
        if (await FindSessionAsync(command, input, cancellationToken) is not { } session)
            return;

        await BindAsync(input, session, cancellationToken);
        await ReplyAsync(input, $"Sessão ativa: {Describe(session)}", session.Id, cancellationToken);
    }

    private async Task StatusAsync(ChannelInput input, CancellationToken cancellationToken)
    {
        var session = await ActiveSessionAsync(input, cancellationToken);
        var mode = await presence.IsAwayAsync(cancellationToken) ? "ligado" : "desligado";
        var text = new System.Text.StringBuilder(session is null ? "Nenhuma sessão ativa nesta conversa." : $"Sessão ativa: {Describe(session)}")
            .Append("\nModo ausente: ").Append(mode).Append('.');
        foreach (var agent in agents.All.OfType<IAttachableAgent>())
        {
            if (await agent.DescribeAsync(cancellationToken) is { } line)
                _ = text.Append('\n').Append(line);
        }

        await ReplyAsync(input, text.ToString(), session?.Id ?? string.Empty, cancellationToken);
    }

    private async Task PairAsync(ChannelInput input, string code, CancellationToken cancellationToken)
    {
        var shortId = IdentityRegistry.ShortId(input.Sender);
        var result = await pairing.TryPairAsync(input.Sender, code, cancellationToken);
        if (result != PairingResult.Paired)
        {
            LogPairingRejected(input.Channel, shortId, result);
            return;
        }

        LogPaired(input.Channel, shortId);
        await ReplyAsync(input, $"Identidade {shortId} pareada neste canal. Envie /ajuda para ver os comandos.", string.Empty, cancellationToken);
    }

    private async Task ListIdentitiesAsync(ChannelInput input, CancellationToken cancellationToken)
    {
        var text = new StringBuilder("Identidades autorizadas:");
        if (identity.IsConfigured(input.Sender))
            _ = text.Append("\n- você, pela configuração (Relay:Responder)");

        foreach (var paired in identity.Paired)
        {
            var shortId = IdentityRegistry.ShortId(paired.Identity);
            var self = paired.Identity == input.Sender ? " (você)" : string.Empty;
            _ = text.Append(CultureInfo.InvariantCulture, $"\n- {shortId} {paired.Identity.Channel}, pareada em {paired.PairedAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC{self}");
        }

        if (identity.Paired.Count == 0)
            _ = text.Append("\nNenhuma identidade pareada. Gere um código no host com --pair.");

        await ReplyAsync(input, text.ToString(), string.Empty, cancellationToken);
    }

    private async Task ForgetAsync(RelayCommand command, ChannelInput input, CancellationToken cancellationToken)
    {
        if (command.Arguments.Count != 1)
        {
            await ReplyAsync(input, "Uso: /esquecer <id> (veja /identidades)", string.Empty, cancellationToken);
            return;
        }

        var target = identity.Paired.Where(item => IdentityRegistry.ShortId(item.Identity).StartsWith(command.Arguments[0].Trim().ToLowerInvariant(), StringComparison.Ordinal)).ToList();
        if (command.Arguments[0].Trim().Length < 4 || target.Count != 1)
        {
            await ReplyAsync(input, $"Identidade pareada '{command.Arguments[0]}' não encontrada (inexistente ou id ambíguo). Veja /identidades.", string.Empty, cancellationToken);
            return;
        }

        var paired = target[0].Identity;
        var shortId = IdentityRegistry.ShortId(paired);
        _ = await identity.RemoveAsync(paired, cancellationToken);
        LogForgotten(paired.Channel, shortId);
        await ReplyAsync(input, $"Identidade {shortId} removida; ela precisa parear de novo para usar o Relay.", string.Empty, cancellationToken);
    }

    private async Task SetPresenceAsync(ChannelInput input, bool away, CancellationToken cancellationToken)
    {
        await presence.SetAwayAsync(away, cancellationToken);
        await ReplyAsync(
            input,
            away
                ? "Modo ausente ligado: avisos e pedidos de permissão das sessões abertas no terminal chegam aqui. Use /presente ao voltar."
                : "Modo ausente desligado: as sessões do terminal voltam a ser tratadas só no terminal.",
            string.Empty,
            cancellationToken);
    }

    private async Task InterruptAsync(ChannelInput input, CancellationToken cancellationToken)
    {
        if (await ActiveRunningAsync(input, cancellationToken) is not ({ } session, { } agent))
            return;

        try
        {
            await agent.InterruptAsync(session, cancellationToken);
        }
        catch (AgentUnavailableException exception)
        {
            await ReplyAsync(input, exception.Message, session.Id, cancellationToken);
            return;
        }

        await ReplyAsync(input, $"Turno da sessão {session.ShortId} interrompido.", session.Id, cancellationToken);
    }

    private async Task HandOffAsync(ChannelInput input, CancellationToken cancellationToken)
    {
        if (await ActiveRunningAsync(input, cancellationToken) is not ({ } session, { } agent))
            return;

        if (session.AgentSessionId is null)
        {
            await ReplyAsync(input, $"A sessão {session.ShortId} ainda não tem id no agente; tente de novo em instantes.", session.Id, cancellationToken);
            return;
        }

        await agent.StopAsync(session, cancellationToken);
        await store.SaveAsync(session with { Owner = SessionOwner.Terminal, Status = SessionStatus.Stopped, UpdatedAt = Now }, cancellationToken);
        await ReplyAsync(
            input,
            // O comando vai numa linha própria: o id curto do Relay (/retomar) não é o id do agente.
            $"Sessão {session.ShortId} liberada para o terminal. No terminal:\n{agent.TerminalCommand(session)}\n"
            + $"Para trazer de volta: /retomar {session.ShortId}",
            session.Id,
            cancellationToken);
    }

    private async Task ResumeAsync(RelayCommand command, ChannelInput input, CancellationToken cancellationToken)
    {
        var session = command.Arguments.Count > 0
            ? await FindSessionAsync(command, input, cancellationToken)
            : await ActiveSessionAsync(input, cancellationToken);
        if (session is null)
        {
            if (command.Arguments.Count == 0)
                await ReplyAsync(input, "Uso: /retomar <id>", string.Empty, cancellationToken);

            return;
        }

        if (session.Owner == SessionOwner.Relay && session.Status is not (SessionStatus.Stopped or SessionStatus.Failed))
        {
            await BindAsync(input, session, cancellationToken);
            await ReplyAsync(input, $"A sessão {session.ShortId} já está com o Relay.", session.Id, cancellationToken);
            return;
        }

        if (session.AgentSessionId is null || !agents.TryGet<IConversationalAgent>(session.Agent, out var agent))
        {
            await ReplyAsync(input, $"A sessão {session.ShortId} não pode ser retomada (sem id no agente ou agente indisponível).", session.Id, cancellationToken);
            return;
        }

        await BindAsync(input, session, cancellationToken);
        if (await StartAgentAsync(input, agent, session, session.AgentSessionId, cancellationToken) is { } resumed)
            await ReplyAsync(input, $"Sessão {resumed.ShortId} retomada pelo Relay.", resumed.Id, cancellationToken);
    }

    private async Task EndAsync(ChannelInput input, CancellationToken cancellationToken)
    {
        if (await ActiveRunningAsync(input, cancellationToken) is not ({ } session, { } agent))
            return;

        await agent.StopAsync(session, cancellationToken);
        await store.SaveAsync(session with { Status = SessionStatus.Stopped, UpdatedAt = Now }, cancellationToken);
        await ReplyAsync(input, $"Sessão {session.ShortId} encerrada. Para continuar a conversa: /retomar {session.ShortId}", session.Id, cancellationToken);
    }

    /// <summary>Inicia o processo do agente e grava o resultado; em falha, marca a sessao como <c>Failed</c>.</summary>
    private async Task<AgentSession?> StartAgentAsync(
        ChannelInput input,
        IConversationalAgent agent,
        AgentSession session,
        string? resume,
        CancellationToken cancellationToken)
    {
        try
        {
            var agentSessionId = await agent.StartAsync(new StartSessionRequest(session.Id, session.Folder, resume, session.MirrorAll), cancellationToken);
            var started = session with
            {
                Owner = SessionOwner.Relay,
                Status = SessionStatus.Idle,
                AgentSessionId = agentSessionId ?? session.AgentSessionId,
                UpdatedAt = Now,
            };
            await store.SaveAsync(started, cancellationToken);
            return started;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogStartFailed(agent.Name, exception.GetType().Name);
            await store.SaveAsync(session with { Status = SessionStatus.Failed, UpdatedAt = Now }, cancellationToken);
            var reason = exception is AgentUnavailableException
                ? exception.Message
                : $"Falha ao iniciar {agent.Name} ({exception.GetType().Name}); veja o log do Relay.";
            await ReplyAsync(input, reason, session.Id, cancellationToken);
            return null;
        }
    }

    private async Task<(AgentSession? Session, IConversationalAgent? Agent)> ActiveRunningAsync(ChannelInput input, CancellationToken cancellationToken)
    {
        var session = await ActiveSessionAsync(input, cancellationToken);
        if (session is null)
        {
            await ReplyAsync(input, "Nenhuma sessão ativa nesta conversa.", string.Empty, cancellationToken);
            return (null, null);
        }

        return (session, await RunningAgentAsync(input, session, cancellationToken));
    }

    private async Task<AgentSession?> FindSessionAsync(RelayCommand command, ChannelInput input, CancellationToken cancellationToken)
    {
        if (command.Arguments.Count == 0)
        {
            await ReplyAsync(input, $"Uso: {command.Name} <id>", string.Empty, cancellationToken);
            return null;
        }

        var session = await store.FindAsync(command.Arguments[0], cancellationToken);
        if (session is null)
            await ReplyAsync(input, $"Sessão '{command.Arguments[0]}' não encontrada (inexistente ou id ambíguo). Use /sessoes.", string.Empty, cancellationToken);

        return session;
    }

    private IConversationalAgent? FindConversationalAgent(string name)
    {
        if (name.Length > 0)
            return agents.TryGet<IConversationalAgent>(name, out var named) ? named : null;

        // O padrão cria conversas novas; agentes que só se conectam a conversas existentes ficam de fora.
        return agents.All.OfType<IConversationalAgent>().FirstOrDefault(agent => agent is not IAttachableAgent);
    }

    /// <summary>Pasta absoluta existente dentro de uma das pastas permitidas, ou <see langword="null"/>.</summary>
    internal string? ResolveFolder(string argument)
    {
        var roots = _sessions.EffectiveRoots();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var expanded = argument switch
        {
            "~" => home,
            _ when argument.StartsWith("~/", StringComparison.Ordinal) => Path.Combine(home, argument[2..]),
            _ => argument,
        };
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(roots[0], expanded)));
        if (!Directory.Exists(full))
            return null;

        // Compara caminhos reais: um link dentro da pasta permitida nao leva para fora dela, e a pasta
        // exibida e a mesma que o agente informa.
        var real = RealPath(full);
        var allowed = roots.Select(RealPath).Any(root =>
            string.Equals(real, root, StringComparison.Ordinal)
            || real.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        return allowed ? real : null;
    }

    /// <summary>Caminho absoluto com todos os links simbolicos resolvidos (como <c>realpath</c>).</summary>
    internal static string RealPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(full) ?? string.Empty;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, part);
            var target = new DirectoryInfo(next).Exists || File.Exists(next)
                ? new FileInfo(next).ResolveLinkTarget(returnFinalTarget: true)
                : null;
            current = target is null ? next : RealPath(target.FullName);
        }

        return Path.TrimEndingDirectorySeparator(current.Length == 0 ? full : current);
    }

    private static string Describe(AgentSession session)
    {
        var owner = session.Owner == SessionOwner.Terminal ? "terminal" : "relay";
        var mirror = session.MirrorAll ? " [espelho: tudo]" : string.Empty;
        return $"{session.ShortId} {session.Agent} {session.Status} ({owner}) {session.Folder}{mirror}";
    }

}
