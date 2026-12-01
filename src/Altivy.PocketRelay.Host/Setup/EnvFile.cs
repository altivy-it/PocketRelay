namespace Altivy.PocketRelay.Host.Setup;

/// <summary>
/// Arquivo no formato do <c>EnvironmentFile</c> do systemd e do <c>env_file</c> do compose
/// (<c>CHAVE=valor</c> por linha, sem <c>export</c> nem aspas), como o <c>relay.env</c>. Alterações
/// preservam comentários e a ordem das linhas.
/// </summary>
internal sealed class EnvFile
{
    private readonly List<string> _lines;

    private EnvFile(IEnumerable<string> lines) => _lines = [.. lines];

    public static EnvFile Empty() => new([]);

    public static EnvFile Parse(string content) => new(content.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n'));

    public static EnvFile Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Valor da linha ativa da chave, ou <c>null</c>.</summary>
    public string? Get(string key) =>
        _lines.Select(line => Split(line)).FirstOrDefault(entry => entry is { } pair && pair.Key == key)?.Value;

    /// <summary>Pares ativos, na ordem do arquivo (a última ocorrência de uma chave vale).</summary>
    public IReadOnlyDictionary<string, string> Values()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in _lines)
        {
            if (Split(line) is { } pair)
                values[pair.Key] = pair.Value;
        }

        return values;
    }

    /// <summary>
    /// Define a chave: troca a linha ativa, ou ativa a linha comentada <c>#CHAVE=</c> do exemplo, ou
    /// acrescenta no fim. Valores com quebra de linha, aspas ou espaços nas pontas são recusados.
    /// </summary>
    public void Set(string key, string value)
    {
        ValidateKey(key);
        if (value.Contains('\n', StringComparison.Ordinal) || value.Contains('\r', StringComparison.Ordinal) || value.Contains('"', StringComparison.Ordinal) || value != value.Trim())
            throw new ArgumentException($"Valor inválido para {key}: sem aspas, quebras de linha ou espaços nas pontas.", nameof(value));

        var line = $"{key}={value}";
        var active = Enumerable.Range(0, _lines.Count).Where(index => Split(_lines[index])?.Key == key).ToList();
        if (active.Count > 0)
        {
            _lines[active[0]] = line;
            for (var index = active.Count - 1; index > 0; index--)
                _lines.RemoveAt(active[index]);

            return;
        }

        var commented = _lines.FindIndex(entry => entry.TrimStart().StartsWith('#') && Split(entry.TrimStart().TrimStart('#'))?.Key == key);
        if (commented >= 0)
            _lines[commented] = line;
        else
            _lines.Add(line);
    }

    /// <summary>Remove as linhas ativas cujas chaves começam com o prefixo; devolve quantas removeu.</summary>
    public int RemoveWithPrefix(string prefix) => _lines.RemoveAll(line => Split(line)?.Key.StartsWith(prefix, StringComparison.Ordinal) == true);

    /// <summary>Chaves <c>RELAY_*</c> como configuração do .NET (<c>RELAY_Relay__A__B</c> vira <c>Relay:A:B</c>).</summary>
    public IReadOnlyDictionary<string, string?> ToConfiguration(string prefix) =>
        Values()
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key[prefix.Length..].Replace("__", ":", StringComparison.Ordinal), pair => (string?)pair.Value, StringComparer.OrdinalIgnoreCase);

    public override string ToString() => string.Join('\n', _lines) + "\n";

    private static (string Key, string Value)? Split(string line)
    {
        if (line.Length == 0 || line.TrimStart().StartsWith('#'))
            return null;

        var equals = line.IndexOf('=', StringComparison.Ordinal);
        if (equals <= 0)
            return null;

        var key = line[..equals].Trim();
        return IsValidKey(key) ? (key, line[(equals + 1)..].Trim()) : null;
    }

    private static bool IsValidKey(string key) =>
        key.Length > 0 && (char.IsAsciiLetter(key[0]) || key[0] == '_') && key.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static void ValidateKey(string key)
    {
        if (!IsValidKey(key))
            throw new ArgumentException($"Chave inválida: {key}.", nameof(key));
    }
}
