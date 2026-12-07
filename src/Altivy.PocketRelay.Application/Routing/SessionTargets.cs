using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Application.Routing;

/// <summary>
/// Sessão pelo nome do repositório (a pasta), para <c>@api texto</c> e <c>/usar api</c> (S7-03). Entre
/// sessões do mesmo repositório, vale a que está em execução; se nenhuma estiver, a mais recente.
/// </summary>
internal static class SessionTargets
{
    /// <summary>Prefixo que endereça uma mensagem: <c>@&lt;repositório ou id&gt; texto</c>.</summary>
    public const char Prefix = '@';

    /// <summary>Separa <c>@alvo texto</c>; <see langword="null"/> quando o texto não começa com um alvo.</summary>
    public static (string Target, string Text)? Split(string message)
    {
        var text = message.TrimStart();
        if (text.Length < 2 || text[0] != Prefix || char.IsWhiteSpace(text[1]) || text[1] == Prefix)
            return null;

        var end = text.IndexOfAny([' ', '\n', '\t', '\r']);
        return end < 0 ? (text[1..], string.Empty) : (text[1..end], text[(end + 1)..].TrimStart());
    }

    /// <summary>Sessões cujo repositório tem o nome <paramref name="name"/> (sem diferenciar maiúsculas).</summary>
    public static IReadOnlyList<AgentSession> Match(IEnumerable<AgentSession> sessions, string name)
    {
        var matches = sessions.Where(session => string.Equals(session.Repository, name, StringComparison.OrdinalIgnoreCase)).ToList();
        var running = matches.Where(session => session.Status is not (SessionStatus.Stopped or SessionStatus.Failed)).ToList();
        return running.Count > 0 ? running : [.. matches.OrderByDescending(session => session.UpdatedAt).Take(1)];
    }
}
