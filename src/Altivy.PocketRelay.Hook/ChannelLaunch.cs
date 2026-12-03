namespace Altivy.PocketRelay.Hook;

/// <summary>
/// Como o Claude Code abriu o servidor de channel. Registrado no escopo do usuário, o servidor sobe
/// em toda sessão; só age como canal quando o processo pai (o <c>claude</c>) recebeu
/// <c>--dangerously-load-development-channels server:pocket-relay</c> ou <c>--channels server:pocket-relay</c>.
/// Nas outras sessões (inclusive as <c>claude -p</c> do Relay) fica inerte: sem ferramentas e sem canal.
/// </summary>
/// <param name="Active">Sessão aberta com o canal do Pocket Relay.</param>
/// <param name="SessionId">Id da sessão do Claude Code (<c>CLAUDE_CODE_SESSION_ID</c>).</param>
/// <param name="Folder">Pasta da sessão (diretório atual do servidor).</param>
internal sealed record ChannelLaunch(bool Active, string SessionId, string Folder)
{
    /// <summary>Nome do servidor no Claude Code (o <c>server:&lt;nome&gt;</c> das flags).</summary>
    public const string NameVariable = "POCKETRELAY_CHANNEL_NAME";

    public const string DefaultName = "pocket-relay";

    private static readonly string[] s_flags = ["--channels", "--dangerously-load-development-channels"];

    public static ChannelLaunch Detect()
    {
        var name = Environment.GetEnvironmentVariable(NameVariable) is { Length: > 0 } custom ? custom : DefaultName;
        var sessionId = Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID") ?? string.Empty;
        var active = sessionId.Length > 0 && ParentArguments() is { } arguments && IsChannelLaunch(arguments, name);
        return new ChannelLaunch(active, sessionId, Environment.CurrentDirectory);
    }

    /// <summary>Indica se os argumentos do <c>claude</c> pedem este servidor como canal.</summary>
    internal static bool IsChannelLaunch(IReadOnlyList<string> arguments, string name)
    {
        var entry = $"server:{name}";
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            foreach (var flag in s_flags)
            {
                if (argument.StartsWith(flag + "=", StringComparison.Ordinal)
                    && argument[(flag.Length + 1)..].Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Contains(entry, StringComparer.Ordinal))
                    return true;

                if (argument != flag)
                    continue;

                for (var value = index + 1; value < arguments.Count && !arguments[value].StartsWith('-'); value++)
                {
                    if (arguments[value].Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Contains(entry, StringComparer.Ordinal))
                        return true;
                }
            }
        }

        return false;
    }

    /// <summary>Argumentos do processo pai, lidos de <c>/proc</c>; <see langword="null"/> fora do Linux ou sem acesso.</summary>
    private static string[]? ParentArguments()
    {
        try
        {
            var stat = File.ReadAllText("/proc/self/stat");
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return int.TryParse(fields[1], out var parent)
                ? File.ReadAllText($"/proc/{parent}/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries)
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
