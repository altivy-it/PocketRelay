namespace Altivy.PocketRelay.Application.Routing;

/// <summary>Pastas de sessão: o argumento de <c>/nova</c> resolvido dentro das pastas permitidas.</summary>
internal static class SessionFolders
{
    /// <summary>Pasta absoluta existente dentro de uma das pastas permitidas, ou <see langword="null"/>.</summary>
    public static string? Resolve(string argument, IReadOnlyList<string> roots)
    {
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
    public static string RealPath(string path)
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
}
