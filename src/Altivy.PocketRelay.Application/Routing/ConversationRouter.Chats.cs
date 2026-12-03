using System.Text;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Application.Routing;

/// <summary>
/// Conversas que já existem num agente (chats do VS Code, sessões do terminal com o channel): <c>/chats</c> lista as que estão nas
/// pastas permitidas, <c>/conectar</c> liga uma delas a uma sessão do Relay e <c>/espelho</c> escolhe
/// se o canal mostra só os turnos enviados por ele ou todos.
/// </summary>
internal sealed partial class ConversationRouter
{
    internal const string MirrorRelay = "teams";
    internal const string MirrorAllTurns = "tudo";
    private const int MinimumChatPrefix = 4;

    private async Task ListChatsAsync(RelayCommand command, ChannelInput input, CancellationToken cancellationToken)
    {
        if (await AttachableTargetsAsync(command.Arguments.Count > 0 ? command.Arguments[0] : string.Empty, input, cancellationToken) is not { } targets)
            return;

        var text = new StringBuilder();
        var listed = false;
        foreach (var agent in targets)
        {
            if (text.Length > 0)
                _ = text.Append("\n\n");

            var chats = await AllowedChatsAsync(agent, cancellationToken);
            if (chats.Count == 0)
            {
                var roots = string.Join(", ", _sessions.EffectiveRoots());
                _ = text.Append(await agent.EmptyListHintAsync(cancellationToken) ?? $"Nenhum chat de {agent.Name} nas pastas permitidas ({roots}).");
                continue;
            }

            listed = true;
            var attached = await AttachedSessionsAsync(agent, cancellationToken);
            _ = text.Append("Chats de ").Append(agent.Name).Append(" (mais recentes primeiro; * = já conectado a uma sessão):");
            foreach (var (chat, folder) in chats)
            {
                var marker = attached.ContainsKey(chat.Id) ? "*" : "-";
                _ = text.Append('\n').Append(marker).Append(' ').Append(chat.ShortId).Append(' ').Append(chat.Title).Append(" (").Append(folder).Append(')');
            }
        }

        if (listed)
            _ = text.Append("\nPara conduzir um chat daqui: /conectar <id> [teams|tudo]");

        await ReplyAsync(input, text.ToString(), string.Empty, cancellationToken);
    }

    private async Task AttachAsync(RelayCommand command, ChannelInput input, CancellationToken cancellationToken)
    {
        var mirror = command.Arguments.Skip(1).Select(ParseMirror).FirstOrDefault(value => value is not null);
        var requested = command.Arguments.Skip(1).FirstOrDefault(argument => ParseMirror(argument) is null) ?? string.Empty;
        if (command.Arguments.Count == 0 || command.Arguments.Count > 3)
        {
            await ReplyAsync(input, "Uso: /conectar <chat> [agente] [teams|tudo] (veja /chats)", string.Empty, cancellationToken);
            return;
        }

        if (await AttachableTargetsAsync(requested, input, cancellationToken) is not { } targets)
            return;

        var prefix = command.Arguments[0].Trim();
        var matches = new List<(IAttachableAgent Agent, (AgentConversation Chat, string Folder) Item)>();
        foreach (var candidate in targets)
        {
            matches.AddRange((await AllowedChatsAsync(candidate, cancellationToken))
                .Where(item => item.Chat.ShortId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || item.Chat.Id.EndsWith("/" + prefix, StringComparison.OrdinalIgnoreCase))
                .Select(item => (candidate, item)));
        }

        if (prefix.Length < MinimumChatPrefix || matches.Count != 1)
        {
            await ReplyAsync(input, $"Chat '{prefix}' não encontrado nas pastas permitidas (inexistente ou id ambíguo). Use /chats.", string.Empty, cancellationToken);
            return;
        }

        var (agent, (chat, folder)) = matches[0];
        var existing = (await AttachedSessionsAsync(agent, cancellationToken)).GetValueOrDefault(chat.Id);
        var session = existing is null
            ? AgentSession.Create(agent.Name, folder, Now) with { AgentSessionId = chat.Id, MirrorAll = mirror ?? false }
            : existing with { MirrorAll = mirror ?? existing.MirrorAll, UpdatedAt = Now };
        await store.SaveAsync(session, cancellationToken);
        await BindAsync(input, session, cancellationToken);

        var running = existing is { Owner: SessionOwner.Relay } && existing.Status is not (SessionStatus.Stopped or SessionStatus.Failed or SessionStatus.Starting);
        if (running)
        {
            agent.SetMirror(session, session.MirrorAll);
            await ReplyAsync(input, $"Sessão {session.ShortId} já conduz o chat '{chat.Title}'; agora é a ativa nesta conversa. {MirrorText(session)}", session.Id, cancellationToken);
            return;
        }

        if (await StartAgentAsync(input, agent, session, chat.Id, cancellationToken) is { } started)
        {
            await ReplyAsync(
                input,
                $"Sessão {started.ShortId} conectada ao chat '{chat.Title}' de {agent.Name} em {folder}. As mensagens daqui vão para esse chat; "
                + $"as aprovações dele chegam aqui. {MirrorText(started)}",
                started.Id,
                cancellationToken);
        }
    }

    private async Task MirrorAsync(RelayCommand command, ChannelInput input, CancellationToken cancellationToken)
    {
        var session = await ActiveSessionAsync(input, cancellationToken);
        if (session is null || !agents.TryGet<IAttachableAgent>(session.Agent, out var agent))
        {
            await ReplyAsync(input, "O espelho vale para sessões conectadas a um chat existente (/conectar).", session?.Id ?? string.Empty, cancellationToken);
            return;
        }

        if (command.Arguments.Count == 0)
        {
            await ReplyAsync(input, $"Sessão {session.ShortId}: {MirrorText(session)} Use /espelho {MirrorRelay} ou /espelho {MirrorAllTurns}.", session.Id, cancellationToken);
            return;
        }

        if (command.Arguments.Count != 1 || ParseMirror(command.Arguments[0]) is not { } mirrorAll)
        {
            await ReplyAsync(input, $"Uso: /espelho [{MirrorRelay}|{MirrorAllTurns}]", session.Id, cancellationToken);
            return;
        }

        var updated = session with { MirrorAll = mirrorAll, UpdatedAt = Now };
        await store.SaveAsync(updated, cancellationToken);
        agent.SetMirror(updated, mirrorAll);
        await ReplyAsync(input, $"Sessão {updated.ShortId}: {MirrorText(updated)}", updated.Id, cancellationToken);
    }

    /// <summary>O agente pedido pelo nome ou, sem nome, todos os que se conectam a conversas existentes.</summary>
    private async Task<IReadOnlyList<IAttachableAgent>?> AttachableTargetsAsync(string name, ChannelInput input, CancellationToken cancellationToken)
    {
        if (name.Length > 0 || !agents.All.OfType<IAttachableAgent>().Any())
            return await AttachableAgentAsync(name, input, cancellationToken) is { } agent ? [agent] : null;

        return [.. agents.All.OfType<IAttachableAgent>()];
    }

    /// <summary>Agente pelo nome, ou o primeiro que se conecta a conversas existentes.</summary>
    private async Task<IAttachableAgent?> AttachableAgentAsync(string name, ChannelInput input, CancellationToken cancellationToken)
    {
        var agent = name.Length > 0
            ? (agents.TryGet<IAttachableAgent>(name, out var named) ? named : null)
            : agents.All.OfType<IAttachableAgent>().FirstOrDefault();

        if (agent is null)
        {
            var reason = name.Length > 0
                ? $"Agente '{name}' não encontrado ou sem conversas existentes para conectar."
                : "Nenhum agente com conversas existentes habilitado (ex.: agent-host do VS Code).";
            await ReplyAsync(input, reason, string.Empty, cancellationToken);
        }

        return agent;
    }

    /// <summary>Conversas do agente cuja pasta existe e está dentro das pastas permitidas (pasta real).</summary>
    private async Task<List<(AgentConversation Chat, string Folder)>> AllowedChatsAsync(IAttachableAgent agent, CancellationToken cancellationToken)
    {
        var allowed = new List<(AgentConversation, string)>();
        foreach (var chat in await agent.ListConversationsAsync(cancellationToken))
        {
            if (chat.Folder is { Length: > 0 } && ResolveFolder(chat.Folder) is { } folder)
                allowed.Add((chat, folder));
        }

        return allowed;
    }

    private async Task<Dictionary<string, AgentSession>> AttachedSessionsAsync(IAttachableAgent agent, CancellationToken cancellationToken) =>
        (await store.ListAsync(cancellationToken))
            .Where(session => session.Agent == agent.Name && session.AgentSessionId is not null)
            .GroupBy(session => session.AgentSessionId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    internal static bool? ParseMirror(string value) => value.Trim().ToLowerInvariant() switch
    {
        MirrorRelay or "relay" => false,
        MirrorAllTurns or "all" or "todos" => true,
        _ => null,
    };

    private static string MirrorText(AgentSession session) => session.MirrorAll
        ? "Espelho: tudo (todos os turnos do chat aparecem aqui)."
        : "Espelho: teams (só os turnos enviados daqui aparecem aqui).";
}
