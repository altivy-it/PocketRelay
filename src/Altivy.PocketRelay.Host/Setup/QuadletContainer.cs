using System.Text;

namespace Altivy.PocketRelay.Host.Setup;

/// <summary>
/// Relay em container pelo Quadlet do Podman (S7-01): o <c>pocketrelay.container</c> em
/// <c>~/.config/containers/systemd</c> vira o serviço de usuário <c>pocketrelay.service</c>, com início no
/// boot (linger), reinício e healthcheck (<c>--health</c>). O arquivo é gerado a partir do
/// <c>container.env</c> (o mesmo do compose) e regerado a cada upgrade ou rollback, com a imagem da versão.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class QuadletContainer(InstallLayout layout, IProcessRunner runner)
{
    public const string UnitName = "pocketrelay.service";
    public const string FileName = "pocketrelay.container";
    public const string CopilotBinaryKey = "RELAY_COPILOT_BIN";
    public const string CopilotDirectoryKey = "RELAY_COPILOT_DIR";

    /// <summary>Primeira versão do Podman com <c>Notify=healthy</c> (pronto só depois do primeiro healthcheck).</summary>
    public static readonly Version MinimumPodman = new(5, 0);

    /// <summary>Dados do container: banco, HOME e o estado de saúde lido pelo healthcheck.</summary>
    internal const string DataMount = "/var/lib/pocketrelay";

    public bool IsInstalled => File.Exists(layout.QuadletFile);

    /// <summary>Versão do Podman instalada, ou <see langword="null"/> sem Podman.</summary>
    public async Task<Version?> PodmanVersionAsync(CancellationToken cancellationToken)
    {
        if (runner.Find("podman") is not { } podman)
            return null;

        var output = (await runner.RunAsync(podman, ["--version"], cancellationToken)).Output.Trim();
        var text = output.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
        var core = text.Split('-', '+')[0];
        return Version.TryParse(core, out var version) ? version : null;
    }

    /// <summary>Podman com Quadlet e systemd de usuário: o modo container padrão.</summary>
    public async Task<bool> IsSupportedAsync(CancellationToken cancellationToken) =>
        runner.Find("systemctl") is not null && await PodmanVersionAsync(cancellationToken) is { } version && version >= MinimumPodman;

    /// <summary>
    /// Conteúdo do <c>pocketrelay.container</c>. Monta o mesmo que o compose (configuração somente leitura,
    /// dados, projetos e Claude Code do host) mais, quando definidos, o socket dos hooks e o Copilot CLI.
    /// </summary>
    public static string Render(EnvFile env)
    {
        string Required(string key) => env.Get(key) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{key} ausente no container.env: rode pocket-relay setup.");
        string? Optional(string key) => env.Get(key) is { Length: > 0 } value ? value : null;

        var (config, data, projects, claudeDir, claudeBin) = (Required("RELAY_CONFIG_DIR"), Required("RELAY_DATA_DIR"), Required("RELAY_PROJECTS_DIR"), Required("RELAY_CLAUDE_DIR"), Required("RELAY_CLAUDE_BIN"));
        var text = new StringBuilder();
        void Line(string line) => text.Append(line).Append('\n');

        Line("# Gerado por pocket-relay setup a partir de ~/.config/relay/container.env (docs/container.md).");
        Line("# O upgrade e o rollback regeram este arquivo; mudanças manuais se perdem.");
        Line("[Unit]");
        Line("Description=Altivy Pocket Relay em container (sessoes remotas de agentes pelo Teams)");
        Line("Wants=network-online.target");
        Line("After=network-online.target");
        Line(string.Empty);
        Line("[Container]");
        Line("ContainerName=pocketrelay");
        Line($"Image=localhost/pocketrelay:{Required("RELAY_IMAGE_TAG")}");
        Line("# O Agent Host so aceita loopback; o Relay so faz conexoes de saida e nao abre portas.");
        Line("Network=host");
        Line("# keep-id: o UID do host dentro do container, dono dos secrets, dos projetos e de ~/.claude.");
        Line("UserNS=keep-id");
        Line($"User={Required("RELAY_UID")}:{Required("RELAY_GID")}");
        Line("ReadOnly=true");
        Line("Tmpfs=/tmp");
        Line("DropCapability=ALL");
        Line("NoNewPrivileges=true");
        Line("SecurityLabelDisable=true");
        Line($"EnvironmentFile={config}/relay.env");
        Environment("RELAY_Relay__Persistence__DatabaseFile", $"{DataMount}/pocketrelay.db");
        Environment("RELAY_Relay__Health__File", $"{DataMount}/health.json");
        Environment("HOME", $"{DataMount}/home");
        Environment("RELAY_Relay__Sessions__AllowedRoots__0", projects);
        Environment("RELAY_Relay__ClaudeCode__Executable", "/usr/local/bin/claude");
        Environment("CLAUDE_CONFIG_DIR", claudeDir);
        foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY" })
        {
            if (Optional(name) is { } proxy)
                Environment(name, proxy);
        }

        Environment("NO_PROXY", Optional("NO_PROXY") ?? "127.0.0.1,localhost");
        Line($"Volume={config}:{config}:ro");
        Line($"Volume={data}:{DataMount}");
        Line($"Volume={projects}:{projects}");
        Line($"Volume={claudeDir}:{claudeDir}");
        Line($"Volume={claudeBin}:/usr/local/bin/claude:ro");
        if (Optional(ContainerCompose.HooksDirectoryKey) is { } hooks)
        {
            Line("# Modo ausente: o pocket-relay-hook do host fala com o Relay por este socket.");
            Environment("RELAY_Relay__Hooks__SocketPath", "/run/pocketrelay/hooks.sock");
            Line($"Volume={hooks}:/run/pocketrelay");
        }

        if (Optional(CopilotBinaryKey) is { } copilot)
        {
            Line("# Copilot CLI (agente acp) e a configuracao dele, do host.");
            Line($"Volume={copilot}:/usr/local/bin/copilot:ro");
            if (Optional(CopilotDirectoryKey) is { } copilotDir)
                Line($"Volume={copilotDir}:{DataMount}/home/.copilot");
        }

        Line("# Saude: --health le o estado gravado pelo Relay; sem resposta por 3 verificacoes, reinicia.");
        Line("HealthCmd=/opt/pocketrelay/Altivy.PocketRelay.Host --health");
        Line("HealthInterval=30s");
        Line("HealthTimeout=10s");
        Line("HealthRetries=3");
        Line("HealthStartPeriod=1m");
        Line("HealthOnFailure=kill");
        Line("Notify=healthy");
        Line("LogDriver=k8s-file");
        Line("# podman logs pocketrelay; o arquivo do container e limitado a 10 MB.");
        Line("LogOpt=max-size=10m");
        Line(string.Empty);
        Line("[Service]");
        Line("Restart=always");
        Line("RestartSec=10");
        Line("TimeoutStartSec=300");
        Line("TimeoutStopSec=40");
        Line(string.Empty);
        Line("[Install]");
        Line("WantedBy=default.target");
        return text.ToString();

        void Environment(string key, string value) =>
            Line(value.Contains(' ', StringComparison.Ordinal) ? $"Environment=\"{key}={value}\"" : $"Environment={key}={value}");
    }

    /// <summary>Monta a imagem <c>localhost/pocketrelay:&lt;versão&gt;</c> a partir do pacote da versão.</summary>
    public async Task<ProcessResult> BuildImageAsync(string version, EnvFile env, CancellationToken cancellationToken)
    {
        var podman = runner.Find("podman") ?? throw new InvalidOperationException("podman não encontrado no PATH.");
        List<string> arguments = ["build", "-f", "container/Containerfile", "-t", $"localhost/pocketrelay:{version}"];
        if (env.Get("RELAY_BASE_IMAGE") is { Length: > 0 } baseImage)
            arguments.AddRange(["--build-arg", $"BASE_IMAGE={baseImage}"]);

        arguments.Add(".");
        return await runner.RunAsync(podman, arguments, cancellationToken, passthrough: true, workingDirectory: layout.VersionDirectory(version));
    }

    /// <summary>
    /// Ativa a <paramref name="version"/>: monta a imagem, grava a tag no <c>container.env</c>, regera o
    /// Quadlet e reinicia o serviço. Com <c>Notify=healthy</c>, o reinício só conclui depois do primeiro
    /// healthcheck aprovado. Devolve se o Relay ficou saudável.
    /// </summary>
    public async Task<(bool Started, string Error)> DeployAsync(string version, CancellationToken cancellationToken)
    {
        var env = EnvFile.Load(layout.ContainerEnv);
        var build = await BuildImageAsync(version, env, cancellationToken);
        if (!build.Succeeded)
            return (false, $"podman build falhou (código {build.ExitCode}).");

        env.Set("RELAY_IMAGE_TAG", version);
        PrivateFiles.Write(layout.ContainerEnv, env.ToString());
        await WriteAsync(env, cancellationToken);
        var restart = await SystemctlAsync(cancellationToken, "restart", UnitName);
        return restart.Succeeded
            ? (true, string.Empty)
            : (false, $"systemctl --user restart {UnitName} falhou: {restart.Error.Trim()} (systemctl --user status {UnitName}; podman logs pocketrelay)");
    }

    /// <summary>Grava o Quadlet e recarrega o systemd, que gera o <c>pocketrelay.service</c>.</summary>
    public async Task WriteAsync(EnvFile env, CancellationToken cancellationToken)
    {
        PrivateFiles.EnsureDirectory(Path.GetDirectoryName(layout.QuadletFile)!);
        PrivateFiles.Write(layout.QuadletFile, Render(env));
        _ = await SystemctlAsync(cancellationToken, "daemon-reload");
    }

    public async Task<string> StateAsync(CancellationToken cancellationToken) =>
        (await SystemctlAsync(cancellationToken, "is-active", UnitName)).Output.Trim();

    /// <summary>Para o serviço, remove o Quadlet e recarrega o systemd (a imagem local fica).</summary>
    public async Task RemoveAsync(CancellationToken cancellationToken)
    {
        _ = await SystemctlAsync(cancellationToken, "stop", UnitName);
        if (File.Exists(layout.QuadletFile))
            File.Delete(layout.QuadletFile);

        _ = await SystemctlAsync(cancellationToken, "daemon-reload");
    }

    private async Task<ProcessResult> SystemctlAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        var systemctl = runner.Find("systemctl") ?? throw new InvalidOperationException("systemctl não encontrado: o Quadlet exige systemd de usuário.");
        return await runner.RunAsync(systemctl, ["--user", .. arguments], cancellationToken);
    }
}
