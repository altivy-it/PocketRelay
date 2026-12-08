using System.Text;

namespace Altivy.PocketRelay.Application.Routing;

internal enum CommandKind
{
    Unknown = 0,
    New = 1,
    Sessions = 2,
    Use = 3,
    Status = 4,
    Stop = 5,
    Terminal = 6,
    Resume = 7,
    End = 8,
    Help = 9,
    Away = 10,
    Present = 11,
    Pair = 12,
    Identities = 13,
    Forget = 14,
    NewCard = 15,
    Chats = 16,
    Attach = 17,
    Mirror = 18,
    Delete = 19,
}

/// <summary>Comando do Relay digitado no canal.</summary>
/// <param name="Kind">Comando reconhecido, ou <see cref="CommandKind.Unknown"/>.</param>
/// <param name="Name">Nome digitado (ex.: <c>/nova</c>).</param>
/// <param name="Arguments">Argumentos; aspas duplas agrupam valores com espacos.</param>
internal sealed record RelayCommand(CommandKind Kind, string Name, IReadOnlyList<string> Arguments);

/// <summary>Reconhece comandos (<c>/nova</c>, <c>/sessoes</c>...) e deixa o resto como mensagem ao agente.</summary>
internal static class CommandParser
{
    /// <summary>Prefixo que envia ao agente um texto que comeca com <c>/</c> (ex.: <c>//home/x</c> vira <c>/home/x</c>).</summary>
    public const string Escape = "//";

    private static readonly Dictionary<string, CommandKind> s_names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/nova"] = CommandKind.New,
        ["/new"] = CommandKind.New,
        ["/sessoes"] = CommandKind.Sessions,
        ["/sessões"] = CommandKind.Sessions,
        ["/sessions"] = CommandKind.Sessions,
        ["/usar"] = CommandKind.Use,
        ["/use"] = CommandKind.Use,
        ["/status"] = CommandKind.Status,
        ["/parar"] = CommandKind.Stop,
        ["/stop"] = CommandKind.Stop,
        ["/terminal"] = CommandKind.Terminal,
        ["/retomar"] = CommandKind.Resume,
        ["/resume"] = CommandKind.Resume,
        ["/encerrar"] = CommandKind.End,
        ["/end"] = CommandKind.End,
        ["/excluir"] = CommandKind.Delete,
        ["/delete"] = CommandKind.Delete,
        ["/ajuda"] = CommandKind.Help,
        ["/help"] = CommandKind.Help,
        ["/ausente"] = CommandKind.Away,
        ["/away"] = CommandKind.Away,
        ["/presente"] = CommandKind.Present,
        ["/present"] = CommandKind.Present,
        ["/parear"] = CommandKind.Pair,
        ["/pair"] = CommandKind.Pair,
        ["/identidades"] = CommandKind.Identities,
        ["/identities"] = CommandKind.Identities,
        ["/esquecer"] = CommandKind.Forget,
        ["/forget"] = CommandKind.Forget,
        ["/novo-cartao"] = CommandKind.NewCard,
        ["/novo-cartão"] = CommandKind.NewCard,
        ["/new-card"] = CommandKind.NewCard,
        ["/chats"] = CommandKind.Chats,
        ["/conectar"] = CommandKind.Attach,
        ["/attach"] = CommandKind.Attach,
        ["/espelho"] = CommandKind.Mirror,
        ["/mirror"] = CommandKind.Mirror,
    };

    /// <summary>Comando reconhecido, ou <see langword="null"/> quando o texto e uma mensagem ao agente.</summary>
    public static RelayCommand? Parse(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith('/') || trimmed.StartsWith(Escape, StringComparison.Ordinal))
            return null;

        var tokens = Tokenize(trimmed);
        var name = tokens[0];
        return new RelayCommand(s_names.GetValueOrDefault(name, CommandKind.Unknown), name, tokens[1..]);
    }

    /// <summary>Texto a entregar ao agente: remove uma barra do escape <c>//</c>.</summary>
    public static string MessageText(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith(Escape, StringComparison.Ordinal) || trimmed.StartsWith("@@", StringComparison.Ordinal) ? trimmed[1..] : text;
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var character in text)
        {
            if (character == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (char.IsWhiteSpace(character) && !quoted)
            {
                Flush();
                continue;
            }

            _ = current.Append(character);
        }

        Flush();
        return tokens;

        void Flush()
        {
            if (current.Length == 0)
                return;

            tokens.Add(current.ToString());
            _ = current.Clear();
        }
    }
}
