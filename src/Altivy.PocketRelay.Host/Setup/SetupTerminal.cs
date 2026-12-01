using System.Text;

namespace Altivy.PocketRelay.Host.Setup;

/// <summary>
/// Perguntas do assistente. Cada pergunta tem uma chave estável (<c>MODE</c>, <c>OBJECT_ID</c>...), que
/// é também o nome da resposta no modo não interativo (<c>POCKETRELAY_&lt;CHAVE&gt;</c> no arquivo de
/// respostas). Secrets nunca vêm por argumento nem variável: no terminal, são digitados sem eco; no
/// arquivo de respostas, vêm de um arquivo privado indicado por <c>POCKETRELAY_&lt;CHAVE&gt;_FILE</c>.
/// </summary>
internal interface ISetupTerminal
{
    TextWriter Output { get; }

    /// <summary>Pergunta com resposta livre; <paramref name="validate"/> devolve a mensagem de erro ou <c>null</c>.</summary>
    string Ask(string key, string question, string? defaultValue, Func<string, string?> validate);

    /// <summary>Pergunta por um secret, sem eco no terminal.</summary>
    string AskSecret(string key, string question, Func<string, string?> validate);

    bool Confirm(string key, string question, bool defaultValue);

    /// <summary>Escolha entre opções; devolve o índice.</summary>
    int Choose(string key, string question, IReadOnlyList<string> options, int defaultIndex);
}

/// <summary>Assistente interativo no terminal.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class ConsoleSetupTerminal : ISetupTerminal
{
    public TextWriter Output => Console.Out;

    public string Ask(string key, string question, string? defaultValue, Func<string, string?> validate)
    {
        while (true)
        {
            Console.Write(defaultValue is null ? $"{question}: " : $"{question} [{defaultValue}]: ");
            var answer = Console.ReadLine() ?? throw new OperationCanceledException("Entrada encerrada.");
            answer = answer.Trim();
            if (answer.Length == 0 && defaultValue is not null)
                answer = defaultValue;

            if (validate(answer) is not { } problem)
                return answer;

            Console.WriteLine($"  {problem}");
        }
    }

    public string AskSecret(string key, string question, Func<string, string?> validate)
    {
        while (true)
        {
            Console.Write($"{question} (não aparece na tela): ");
            var answer = ReadHidden().Trim();
            if (validate(answer) is not { } problem)
                return answer;

            Console.WriteLine($"  {problem}");
        }
    }

    public bool Confirm(string key, string question, bool defaultValue)
    {
        while (true)
        {
            Console.Write($"{question} [{(defaultValue ? "S/n" : "s/N")}]: ");
            var answer = (Console.ReadLine() ?? throw new OperationCanceledException("Entrada encerrada.")).Trim();
            if (SetupAnswers.TryParseBoolean(answer, defaultValue, out var value))
                return value;

            Console.WriteLine("  Responda s ou n.");
        }
    }

    public int Choose(string key, string question, IReadOnlyList<string> options, int defaultIndex)
    {
        Console.WriteLine(question);
        for (var index = 0; index < options.Count; index++)
            Console.WriteLine($"  {index + 1}) {options[index]}");

        var answer = Ask(key, "Escolha", (defaultIndex + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            text => int.TryParse(text, out var number) && number >= 1 && number <= options.Count ? null : $"Digite um número de 1 a {options.Count}.");
        return int.Parse(answer, System.Globalization.CultureInfo.InvariantCulture) - 1;
    }

    private static string ReadHidden()
    {
        if (Console.IsInputRedirected)
        {
            Console.WriteLine();
            return Console.ReadLine() ?? throw new OperationCanceledException("Entrada encerrada.");
        }

        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return text.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                    _ = text.Remove(text.Length - 1, 1);
            }
            else if (!char.IsControl(key.KeyChar))
            {
                _ = text.Append(key.KeyChar);
            }
        }
    }
}

/// <summary>
/// Modo não interativo (<c>setup --answers &lt;arquivo&gt;</c>), para automação: as respostas vêm de
/// um arquivo <c>POCKETRELAY_&lt;CHAVE&gt;=valor</c>. Sem a resposta, vale o padrão da pergunta;
/// sem padrão, ou com resposta inválida, o assistente para com erro.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class SetupAnswers(IReadOnlyDictionary<string, string> answers, TextWriter output) : ISetupTerminal
{
    public const string Prefix = "POCKETRELAY_";

    public TextWriter Output => output;

    public static SetupAnswers Load(string path, TextWriter output) => new(EnvFile.Load(path).Values(), output);

    public string Ask(string key, string question, string? defaultValue, Func<string, string?> validate)
    {
        var answer = answers.TryGetValue(Prefix + key, out var value) ? value : defaultValue
            ?? throw new InvalidOperationException($"Resposta ausente: {Prefix}{key} ({question}).");
        if (validate(answer) is { } problem)
            throw new InvalidOperationException($"Resposta inválida em {Prefix}{key}: {problem}");

        output.WriteLine($"{question}: {answer}");
        return answer;
    }

    public string AskSecret(string key, string question, Func<string, string?> validate)
    {
        var name = $"{Prefix}{key}_FILE";
        if (!answers.TryGetValue(name, out var path))
            throw new InvalidOperationException($"Resposta ausente: {name} (arquivo privado com {question}).");

        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !PrivateFiles.IsPrivate(path))
            throw new InvalidOperationException($"{name} deve ser um caminho absoluto para um arquivo existente com chmod 600.");

        var secret = File.ReadAllText(path).Trim();
        if (validate(secret) is { } problem)
            throw new InvalidOperationException($"Conteúdo inválido em {name}: {problem}");

        output.WriteLine($"{question}: lido de {path}");
        return secret;
    }

    public bool Confirm(string key, string question, bool defaultValue)
    {
        var answer = answers.TryGetValue(Prefix + key, out var value) ? value : string.Empty;
        if (!TryParseBoolean(answer, defaultValue, out var result))
            throw new InvalidOperationException($"Resposta inválida em {Prefix}{key}: use true ou false.");

        output.WriteLine($"{question}: {(result ? "sim" : "não")}");
        return result;
    }

    public int Choose(string key, string question, IReadOnlyList<string> options, int defaultIndex)
    {
        if (!answers.TryGetValue(Prefix + key, out var value))
            return defaultIndex;

        for (var index = 0; index < options.Count; index++)
        {
            if (string.Equals(options[index].Split(' ')[0], value, StringComparison.OrdinalIgnoreCase))
                return index;
        }

        throw new InvalidOperationException($"Resposta inválida em {Prefix}{key}: {value}. Opções: {string.Join(", ", options.Select(option => option.Split(' ')[0]))}.");
    }

    internal static bool TryParseBoolean(string answer, bool defaultValue, out bool value)
    {
        switch (answer.Trim().ToUpperInvariant())
        {
            case "":
                value = defaultValue;
                return true;
            case "S" or "SIM" or "Y" or "YES" or "TRUE" or "1":
                value = true;
                return true;
            case "N" or "NAO" or "NÃO" or "NO" or "FALSE" or "0":
                value = false;
                return true;
            default:
                value = defaultValue;
                return false;
        }
    }
}
