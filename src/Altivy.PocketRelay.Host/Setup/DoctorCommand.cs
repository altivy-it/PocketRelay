using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Host.Health;

namespace Altivy.PocketRelay.Host.Setup;

/// <summary>
/// <c>doctor</c>: confere instalação, permissões, configuração, agentes, serviço ou container e
/// hooks, e diz o que corrigir. Somente leitura: não altera nada nem contata o canal.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class DoctorCommand
{
    private enum Level
    {
        Ok,
        Warning,
        Problem,
    }

    /// <returns><c>0</c> sem problemas (avisos não contam), <c>1</c> com ao menos um problema.</returns>
    public static async Task<int> RunAsync(SetupContext context, CancellationToken cancellationToken)
    {
        var (layout, output) = (context.Layout, context.Output);
        var problems = 0;
        async Task Report(Level level, string text, string? hint = null)
        {
            problems += level == Level.Problem ? 1 : 0;
            var mark = level switch { Level.Ok => "✓", Level.Warning => "!", _ => "✗" };
            await output.WriteLineAsync($"{mark} {text}");
            if (hint is not null)
                await output.WriteLineAsync($"    → {hint}");
        }

        await output.WriteLineAsync($"Pocket Relay {ProductVersion.Current} ({ProductVersion.Rid})\n");

        // Instalação
        var current = layout.CurrentVersion();
        if (current is null)
            await Report(Level.Problem, $"Nenhuma versão ativa em {layout.CurrentLink}.", "Rode o setup a partir do pacote da release (docs/instalacao.md).");
        else
            await Report(Level.Ok, $"Versão ativa {current}; instaladas: {string.Join(", ", layout.InstalledVersions())}.");

        // Configuração
        if (!File.Exists(layout.RelayEnv))
        {
            await Report(Level.Problem, $"{layout.RelayEnv} não existe.", "Rode: pocket-relay setup");
            return 1;
        }

        await PrivacyAsync(layout.ConfigDirectory, Report);
        await PrivacyAsync(layout.RelayEnv, Report);
        var failures = SetupCommands.Validate(layout.RelayEnv, out var options);
        if (options is null)
        {
            await Report(Level.Problem, "Configuração inválida:", string.Join("\n    → ", failures));
            return 1;
        }

        await Report(Level.Ok, "Configuração válida (mesmo validador do serviço).");
        foreach (var secret in SecretFiles(options))
            await PrivacyAsync(secret, Report);

        if (options.DryRun)
            await Report(Level.Warning, "DryRun=true: nada é publicado no canal.", $"Para operar, RELAY_Relay__DryRun=false em {layout.RelayEnv}.");

        // Agentes
        foreach (var agent in options.EffectiveAgents().Where(agent => agent.Enabled))
            await AgentAsync(context, options, agent, Report, cancellationToken);

        // Execução
        await RunningAsync(context, options, Report, cancellationToken);

        if (File.Exists(layout.LogFile) && LastLine(layout.LogFile, "Relay iniciado") is { } started)
            await Report(Level.Ok, $"Último início no log: {started}");

        await output.WriteLineAsync(problems == 0 ? "\nNenhum problema encontrado." : $"\n{problems} problema(s) encontrado(s).");
        return problems == 0 ? 0 : 1;
    }

    private static async Task AgentAsync(SetupContext context, RelayOptions options, SourceOptions agent, Func<Level, string, string?, Task> report, CancellationToken cancellationToken)
    {
        var runner = context.Runner;
        switch (agent.Type)
        {
            case SourceTypes.ClaudeCode:
                var claude = runner.Find(options.ClaudeCode.Executable);
                if (claude is null && !context.Container.IsConfigured)
                {
                    await report(Level.Problem, $"Agente {agent.Name}: {options.ClaudeCode.Executable} não encontrado no PATH.", "Instale e autentique o Claude Code, ou ajuste RELAY_Relay__ClaudeCode__Executable.");
                    return;
                }

                var version = claude is null ? "no container" : (await runner.RunAsync(claude, ["--version"], cancellationToken)).Output.Trim();
                await report(Level.Ok, $"Agente {agent.Name} (claude-code): {version}.", null);
                if (!File.Exists(Path.Combine(context.Layout.Home, ".claude", ".credentials.json")))
                    await report(Level.Warning, "Credenciais do Claude Code não encontradas em ~/.claude/.credentials.json.", "Autentique com: claude (e /login)");
                return;
            case SourceTypes.ClaudeHooks:
                var link = Path.Combine(context.Layout.BinDirectory, InstallLayout.HookExecutable);
                var registered = ClaudeHookSettings.HasHooks(ClaudeHookSettings.Load(context.Layout.ClaudeSettings));
                await report(File.Exists(link) && registered ? Level.Ok : Level.Problem,
                    $"Agente {agent.Name} (claude-hooks): cliente {(File.Exists(link) ? "instalado" : "ausente")}, hooks {(registered ? "registrados" : "não registrados")}.",
                    File.Exists(link) && registered ? null : "Rode o setup de novo ou siga docs/agentes/claude-code.md (modo ausente).");
                return;
            case SourceTypes.Acp:
                var executable = agent.CommandLine()[0];
                await report(runner.Find(executable) is not null ? Level.Ok : Level.Problem, $"Agente {agent.Name} (acp): {executable} {(runner.Find(executable) is not null ? "encontrado" : "não encontrado no PATH")}.",
                    runner.Find(executable) is not null ? null : "Instale e autentique o agente ACP (ex.: Copilot CLI).");
                return;
            default:
                await report(Level.Ok, $"Agente {agent.Name} ({agent.Type}).", null);
                return;
        }
    }

    /// <summary>Serviço nativo, Quadlet ou compose, e o estado de saúde de quem está rodando.</summary>
    private static async Task RunningAsync(SetupContext context, RelayOptions options, Func<Level, string, string?, Task> report, CancellationToken cancellationToken)
    {
        var layout = context.Layout;
        var service = context.Service;
        if (service.IsInstalled && service.HasSystemctl)
        {
            var state = await service.StateAsync(cancellationToken);
            await report(state == "active" ? Level.Ok : Level.Problem, $"Serviço {InstallLayout.UnitName}: {state}{(await service.IsEnabledAsync(cancellationToken) ? ", habilitado" : ", não habilitado")}.",
                state == "active" ? null : $"systemctl --user status {InstallLayout.UnitName} e o log em {layout.LogFile}");
            if (!await service.HasLingerAsync(cancellationToken))
                await report(Level.Warning, "Linger desligado: o serviço só roda com uma sessão sua aberta.", "loginctl enable-linger \"$USER\" (pode exigir um administrador)");
        }

        if (context.Quadlet.IsInstalled)
        {
            var state = await context.Quadlet.StateAsync(cancellationToken);
            await report(state == "active" ? Level.Ok : Level.Problem, $"Serviço {QuadletContainer.UnitName} (Quadlet): {state}.",
                state == "active" ? null : $"systemctl --user status {QuadletContainer.UnitName} e podman logs pocketrelay");
            await HealthAsync(layout.ContainerHealthFile, container: true, context, report);
        }
        else if (context.Container.IsConfigured)
        {
            await ContainerAsync(context, report, cancellationToken);
            await HealthAsync(layout.ContainerHealthFile, container: true, context, report);
        }

        if (service.IsInstalled && service.HasSystemctl && await service.StateAsync(cancellationToken) == "active")
            await HealthAsync(options.Health.File is { Length: > 0 } file ? file : layout.ServiceHealthFile, container: false, context, report);

        if (!service.IsInstalled && !context.Container.IsConfigured)
            await report(Level.Problem, "Nem o serviço nem o container estão instalados.", "Rode: pocket-relay setup");

        if (service.IsInstalled && (context.Container.IsConfigured || context.Quadlet.IsInstalled))
            await report(Level.Warning, "Serviço e container configurados: não rode os dois ao mesmo tempo.", null);
    }

    /// <summary>Estado de saúde gravado pelo Relay em execução (o mesmo que o <c>--health</c> mostra).</summary>
    private static async Task HealthAsync(string path, bool container, SetupContext context, Func<Level, string, string?, Task> report)
    {
        // No container, o PID gravado é o do namespace dele; a idade do estado basta.
        var health = HealthFile.Read(path);
        var (code, lines) = HealthCommand.Evaluate(health, path, context.Time.GetUtcNow(), container ? _ => true : processId => Directory.Exists($"/proc/{processId}"));
        // Sem arquivo, o Relay em execução pode ser de uma versão anterior ao estado de saúde.
        var level = health is null ? Level.Warning : code != 0 ? Level.Problem : health.State == HealthState.Healthy ? Level.Ok : Level.Warning;
        await report(level, $"Saúde: {lines[0]}", lines.Count > 1 ? string.Join("\n    → ", lines.Skip(1).Select(line => line.Trim())) : null);
    }

    private static async Task ContainerAsync(SetupContext context, Func<Level, string, string?, Task> report, CancellationToken cancellationToken)
    {
        await PrivacyAsync(context.Layout.ContainerEnv, report);
        if (context.Container.Engine() is not { } engine)
        {
            await report(Level.Problem, "container.env existe, mas nem podman nem docker estão no PATH.", null);
            return;
        }

        var result = await context.Runner.RunAsync(context.Runner.Find(engine)!, ["ps", "--filter", "name=pocketrelay", "--format", "{{.Status}}"], cancellationToken);
        var status = result.Output.Trim();
        await report(status.StartsWith("Up", StringComparison.Ordinal) ? Level.Ok : Level.Problem, $"Container pocketrelay ({engine}): {(status.Length > 0 ? status : "não está rodando")}.",
            status.StartsWith("Up", StringComparison.Ordinal) ? null : "relay-compose up -d --build (docs/container.md)");
    }

    private static IEnumerable<string> SecretFiles(RelayOptions options)
    {
        yield return options.CorrelationKeyFile;
        if (options.TeamsChannel() is not null)
            yield return options.Workflow.WebhookUrlFile;

        if (options.Workflow.AuthMode == WorkflowAuthModes.Bearer && options.Workflow.BearerTokenFile.Length > 0)
            yield return options.Workflow.BearerTokenFile;

        if (options.AgentHostSource() is not null)
            yield return options.AgentHost.TokenFile;
    }

    private static async Task PrivacyAsync(string path, Func<Level, string, string?, Task> report)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            await report(Level.Problem, $"{path} não existe.", null);
        else if (!PrivateFiles.IsPrivate(path))
            await report(Level.Problem, $"{path} é acessível por grupo ou outros.", $"chmod {(Directory.Exists(path) ? "700" : "600")} {path}");
        else
            await report(Level.Ok, $"{path} privado.", null);
    }

    private static string? LastLine(string path, string marker)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        string? last = null;
        while (reader.ReadLine() is { } line)
        {
            if (line.Contains(marker, StringComparison.Ordinal))
                last = line.Trim();
        }

        return last;
    }
}
