namespace Altivy.PocketRelay.Host.Setup;

/// <summary>Serviço de usuário do systemd (<c>pocket-relay.service</c>), sem sudo.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class ServiceManager(InstallLayout layout, IProcessRunner runner, TimeProvider time)
{
    private static readonly TimeSpan s_pollInterval = TimeSpan.FromMilliseconds(500);

    public bool IsInstalled => File.Exists(layout.UnitFile);

    public bool HasSystemctl => runner.Find("systemctl") is not null;

    /// <summary>Copia a unidade do pacote ativo e cria as pastas de dados e de log (<c>0700</c>).</summary>
    public async Task InstallUnitAsync(CancellationToken cancellationToken)
    {
        var source = Path.Combine(layout.CurrentDirectory() ?? layout.PackageDirectory, "systemd", InstallLayout.UnitName);
        if (!File.Exists(source))
            throw new InvalidOperationException($"Unidade ausente no pacote: {source}.");

        PrivateFiles.EnsureDirectory(layout.DataDirectory);
        PrivateFiles.EnsureDirectory(layout.StateDirectory);
        PrivateFiles.Copy(source, layout.UnitFile);
        _ = await SystemctlAsync(cancellationToken, "daemon-reload");
    }

    /// <summary>
    /// Troca a unidade instalada pela do pacote <paramref name="toDirectory"/> quando ela é,
    /// sem alterações, a do pacote <paramref name="fromDirectory"/>. Uma unidade personalizada
    /// (por exemplo, a do Ansible) nunca é trocada. Devolve se trocou.
    /// </summary>
    public async Task<bool> RefreshUnitAsync(string fromDirectory, string toDirectory, CancellationToken cancellationToken)
    {
        var from = Path.Combine(fromDirectory, "systemd", InstallLayout.UnitName);
        var to = Path.Combine(toDirectory, "systemd", InstallLayout.UnitName);
        if (!IsInstalled || !File.Exists(from) || !File.Exists(to))
            return false;

        var installed = await File.ReadAllTextAsync(layout.UnitFile, cancellationToken);
        var next = await File.ReadAllTextAsync(to, cancellationToken);
        if (installed == next || installed != await File.ReadAllTextAsync(from, cancellationToken))
            return false;

        PrivateFiles.Write(layout.UnitFile, next);
        _ = await SystemctlAsync(cancellationToken, "daemon-reload");
        return true;
    }

    public Task<ProcessResult> EnableAsync(CancellationToken cancellationToken) => SystemctlAsync(cancellationToken, "enable", InstallLayout.UnitName);

    public Task<ProcessResult> RestartAsync(CancellationToken cancellationToken) => SystemctlAsync(cancellationToken, "restart", InstallLayout.UnitName);

    public Task<ProcessResult> DisableNowAsync(CancellationToken cancellationToken) => SystemctlAsync(cancellationToken, "disable", "--now", InstallLayout.UnitName);

    public async Task<string> StateAsync(CancellationToken cancellationToken) =>
        (await SystemctlAsync(cancellationToken, "is-active", InstallLayout.UnitName)).Output.Trim();

    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken) =>
        (await SystemctlAsync(cancellationToken, "is-enabled", InstallLayout.UnitName)).Output.Trim() == "enabled";

    /// <summary>Remove a unidade e recarrega o systemd.</summary>
    public async Task RemoveUnitAsync(CancellationToken cancellationToken)
    {
        if (File.Exists(layout.UnitFile))
            File.Delete(layout.UnitFile);

        _ = await SystemctlAsync(cancellationToken, "daemon-reload");
    }

    /// <summary>Linger ligado: o serviço sobe no boot sem login.</summary>
    public async Task<bool> HasLingerAsync(CancellationToken cancellationToken)
    {
        if (runner.Find("loginctl") is not { } loginctl)
            return false;

        var result = await runner.RunAsync(loginctl, ["show-user", Environment.UserName, "--property=Linger", "--value"], cancellationToken);
        return result.Output.Trim() == "yes";
    }

    public async Task<ProcessResult> EnableLingerAsync(CancellationToken cancellationToken) =>
        runner.Find("loginctl") is { } loginctl
            ? await runner.RunAsync(loginctl, ["enable-linger", Environment.UserName], cancellationToken)
            : new ProcessResult(127, string.Empty, "loginctl não encontrado.");

    /// <summary>Tamanho atual do log, para esperar só pelas linhas novas.</summary>
    public long LogOffset() => File.Exists(layout.LogFile) ? new FileInfo(layout.LogFile).Length : 0;

    /// <summary>
    /// Espera a linha <c>Relay iniciado</c> no log a partir de <paramref name="offset"/>. Para antes se
    /// o serviço falhar. Devolve se iniciou e as últimas linhas novas do log.
    /// </summary>
    public async Task<(bool Started, string Log)> WaitForStartAsync(long offset, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + timeout;
        var text = string.Empty;
        while (time.GetUtcNow() < deadline)
        {
            text = ReadFrom(offset);
            if (text.Contains("Relay iniciado", StringComparison.Ordinal))
                return (true, Tail(text));

            if (await StateAsync(cancellationToken) == "failed")
                return (false, Tail(text));

            await Task.Delay(s_pollInterval, time, cancellationToken);
        }

        return (false, Tail(text));
    }

    private string ReadFrom(long offset)
    {
        if (!File.Exists(layout.LogFile))
            return string.Empty;

        using var stream = new FileStream(layout.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        _ = stream.Seek(Math.Min(offset, stream.Length), SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Tail(string text) => string.Join('\n', text.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(15));

    private async Task<ProcessResult> SystemctlAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        var systemctl = runner.Find("systemctl") ?? throw new InvalidOperationException("systemctl não encontrado: o serviço de usuário exige systemd.");
        return await runner.RunAsync(systemctl, ["--user", .. arguments], cancellationToken);
    }
}

/// <summary>Relay em container: o compose do pacote ativo, com o <c>container.env</c> do usuário.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class ContainerCompose(InstallLayout layout, IProcessRunner runner)
{
    public const string HooksDirectoryKey = "RELAY_HOOKS_DIR";

    public bool IsConfigured => File.Exists(layout.ContainerEnv);

    /// <summary><c>podman</c> (preferido) ou <c>docker</c>, ou <c>null</c>.</summary>
    public string? Engine() => runner.Find("podman") is not null ? "podman" : runner.Find("docker") is not null ? "docker" : null;

    public IReadOnlyList<string> Arguments(string engine, params string[] command)
    {
        List<string> arguments = ["compose", "--env-file", layout.ContainerEnv, "-f", "container/compose.yaml"];
        if (engine == "podman")
            arguments.AddRange(["-f", "container/compose.podman.yaml"]);

        var env = IsConfigured ? EnvFile.Load(layout.ContainerEnv) : EnvFile.Empty();
        if (env.Get(HooksDirectoryKey) is { Length: > 0 })
            arguments.AddRange(["-f", "container/compose.hooks.yaml"]);

        if (env.Get(QuadletContainer.CopilotBinaryKey) is { Length: > 0 })
            arguments.AddRange(["-f", "container/compose.copilot.yaml"]);

        arguments.AddRange(command);
        return arguments;
    }

    public async Task<ProcessResult> RunAsync(CancellationToken cancellationToken, params string[] command)
    {
        var engine = Engine() ?? throw new InvalidOperationException("Nem podman nem docker encontrados no PATH.");
        var folder = layout.CurrentDirectory() ?? throw new InvalidOperationException("Nenhuma versão ativa em ~/.local/lib/pocketrelay/current.");
        return await runner.RunAsync(runner.Find(engine)!, Arguments(engine, command), cancellationToken, passthrough: true, workingDirectory: folder);
    }

    /// <summary>Função <c>relay-compose</c> para o <c>~/.bashrc</c> (docs/container.md, passo 4).</summary>
    public string ShellFunction(string engine) =>
        $"relay-compose() {{ (cd ~/.local/lib/pocketrelay/current && {engine} {string.Join(' ', Arguments(engine).Select(argument => argument.StartsWith(layout.Home, StringComparison.Ordinal) ? "~" + argument[layout.Home.Length..] : argument))} \"$@\"); }}";
}
