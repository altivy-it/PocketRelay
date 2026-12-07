namespace Altivy.PocketRelay.Host.Setup;

/// <summary>
/// Pastas e arquivos da instalação de usuário (docs/instalacao.md). Os caminhos são os mesmos da
/// unidade <c>systemd/pocket-relay.service</c>, que usa <c>%h</c>: por isso partem sempre do HOME,
/// sem as variáveis XDG.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed record InstallLayout(string Home, string PackageDirectory)
{
    public const string UnitName = "pocket-relay.service";
    public const string HostExecutable = "Altivy.PocketRelay.Host";
    public const string HookExecutable = "pocket-relay-hook";
    public const string CommandLink = "pocket-relay";

    /// <summary>Layout do usuário atual, com o pacote da versão em execução.</summary>
    public static InstallLayout ForCurrentUser() =>
        new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));

    public string ConfigDirectory => Path.Combine(Home, ".config", "relay");

    public string RelayEnv => Path.Combine(ConfigDirectory, "relay.env");

    public string ContainerEnv => Path.Combine(ConfigDirectory, "container.env");

    public string ProxyEnv => Path.Combine(ConfigDirectory, "proxy.env");

    public string CorrelationKey => Path.Combine(ConfigDirectory, "correlation.key");

    public string WorkflowUrl => Path.Combine(ConfigDirectory, "workflow.url");

    /// <summary>Uma pasta por versão e o link <c>current</c> para a ativa.</summary>
    public string LibraryDirectory => Path.Combine(Home, ".local", "lib", "pocketrelay");

    public string CurrentLink => Path.Combine(LibraryDirectory, "current");

    public string DataDirectory => Path.Combine(Home, ".local", "share", "pocketrelay");

    public string StateDirectory => Path.Combine(Home, ".local", "state", "pocketrelay");

    public string LogFile => Path.Combine(StateDirectory, "relay.log");

    public string UnitFile => Path.Combine(Home, ".config", "systemd", "user", UnitName);

    /// <summary>Quadlet do container (gera o serviço <c>pocketrelay.service</c>).</summary>
    public string QuadletFile => Path.Combine(Home, ".config", "containers", "systemd", QuadletContainer.FileName);

    /// <summary>Estado de saúde do serviço nativo (o padrão de <c>Health:File</c> com o HOME do usuário).</summary>
    public string ServiceHealthFile => Path.Combine(StateDirectory, "health.json");

    /// <summary>Estado de saúde do container, gravado no volume de dados.</summary>
    public string ContainerHealthFile => Path.Combine(DataDirectory, "health.json");

    public string BinDirectory => Path.Combine(Home, ".local", "bin");

    public string ClaudeSettings => Path.Combine(Home, ".claude", "settings.json");

    public string VersionDirectory(string version) => Path.Combine(LibraryDirectory, version);

    /// <summary>Pasta apontada por <c>current</c>, ou <c>null</c> sem instalação.</summary>
    public string? CurrentDirectory()
    {
        var link = new FileInfo(CurrentLink);
        if (link.LinkTarget is null)
            return null;

        var target = Path.GetFullPath(link.LinkTarget, LibraryDirectory);
        return Directory.Exists(target) ? target : null;
    }

    /// <summary>Versão apontada por <c>current</c> (nome da pasta), ou <c>null</c>.</summary>
    public string? CurrentVersion() => CurrentDirectory() is { } directory ? Path.GetFileName(directory) : null;

    /// <summary>Versões instaladas, da mais nova para a mais antiga.</summary>
    public IReadOnlyList<string> InstalledVersions() =>
        Directory.Exists(LibraryDirectory)
            ? [.. Directory.EnumerateDirectories(LibraryDirectory)
                .Where(directory => new DirectoryInfo(directory).LinkTarget is null && File.Exists(Path.Combine(directory, HostExecutable)))
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(name => !name.StartsWith('.'))
                .OrderByDescending(name => name, ProductVersion.Comparer)]
            : [];

    /// <summary>O executável em execução já é uma versão instalada em <see cref="LibraryDirectory"/>.</summary>
    public bool RunsFromLibrary() =>
        string.Equals(Path.GetDirectoryName(PackageDirectory), LibraryDirectory, StringComparison.Ordinal);
}
