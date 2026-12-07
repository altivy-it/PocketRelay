using System.Security.Cryptography;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Host.Diagnostics;

namespace Altivy.PocketRelay.Host.Setup;

/// <summary>
/// <c>setup</c>: instala a versão em execução em <c>~/.local/lib/pocketrelay</c>, configura canal e
/// agentes no <c>~/.config/relay/relay.env</c> (secrets em arquivos <c>0600</c>), valida com o mesmo
/// validador do serviço, testa o canal e inicia o serviço de usuário ou o container. Rodar de novo
/// não estraga uma instalação que funciona: a configuração existente só é trocada se você pedir,
/// e com cópia de segurança.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class SetupCommand
{
    public const string AnswersSwitch = "--answers";
    public const string TeamsGuide = "https://github.com/altivy-it/PocketRelay/blob/main/docs/canais/teams.md#1-criar-o-workflow";
    private const string Key = "RELAY_Relay__";

    public static async Task<int> RunAsync(SetupContext context, CancellationToken cancellationToken)
    {
        var (layout, terminal, output) = (context.Layout, context.Terminal, context.Output);
        await output.WriteLineAsync($"Pocket Relay {ProductVersion.Current}: assistente de instalação ({ProductVersion.Rid}).");
        await output.WriteLineAsync("Nada é feito com sudo; secrets ficam em arquivos chmod 600 em ~/.config/relay.\n");

        await InstallPackageAsync(context);

        var container = terminal.Choose("MODE", "Como o Relay vai rodar?",
            ["service (serviço de usuário do systemd, recomendado)", "container (Podman ou Docker, a imagem contém só o Relay)"], 0) == 1;

        PrivateFiles.EnsureDirectory(layout.ConfigDirectory);
        var configure = true;
        if (File.Exists(layout.RelayEnv))
        {
            configure = terminal.Confirm("RECONFIGURE", $"Já existe {layout.RelayEnv}. Reconfigurar canal e agentes? (não = manter e só conferir)", defaultValue: false);
            if (configure)
                await output.WriteLineAsync($"Cópia de segurança: {PrivateFiles.Backup(layout.RelayEnv, context.Time.GetUtcNow())}");
        }

        if (configure)
            await ConfigureAsync(context, container, cancellationToken);

        var failures = SetupCommands.Validate(layout.RelayEnv, out var options);
        if (failures.Count > 0 || options is null)
        {
            await context.Error.WriteLineAsync($"A configuração em {layout.RelayEnv} não é válida:");
            foreach (var failure in failures)
                await context.Error.WriteLineAsync($"  - {failure}");

            await context.Error.WriteLineAsync("Corrija o arquivo (ou rode setup de novo) e confira com: pocket-relay doctor");
            return 1;
        }

        await output.WriteLineAsync("Configuração válida.");
        if (!await ProbeAsync(context, options, cancellationToken))
            return 1;

        await InstallCommandLinksAsync(context, options, cancellationToken);
        var started = container
            ? await StartContainerAsync(context, options, cancellationToken)
            : await StartServiceAsync(context, cancellationToken);
        if (started is null)
            return 1;

        await output.WriteLineAsync(started == true
            ? "\nPronto. No Teams, o cartão de composição chega em instantes; envie /ajuda."
            : "\nInstalação e configuração prontas; o Relay ainda não foi iniciado.");
        await output.WriteLineAsync("Conferir: pocket-relay doctor · atualizar: pocket-relay upgrade · remover: pocket-relay uninstall");
        return 0;
    }

    /// <summary>Copia o pacote em execução para <c>~/.local/lib/pocketrelay/&lt;versão&gt;</c> e o ativa.</summary>
    private static async Task InstallPackageAsync(SetupContext context)
    {
        var (layout, installer) = (context.Layout, context.Installer);
        var version = ProductVersion.Current;
        if (!layout.RunsFromLibrary())
        {
            installer.InstallRunningPackage(version);
            await context.Output.WriteLineAsync($"Versão {version} em {layout.VersionDirectory(version)}.");
        }
        else
        {
            version = Path.GetFileName(layout.PackageDirectory);
        }

        var current = layout.CurrentVersion();
        if (current == version)
            return;

        if (current is null || context.Terminal.Confirm("ACTIVATE", $"Ativar a versão {version} (ativa hoje: {current})?", defaultValue: true))
        {
            installer.Activate(version);
            await context.Output.WriteLineAsync($"Versão ativa: {version} ({layout.CurrentLink}).");
        }
    }

    private static async Task ConfigureAsync(SetupContext context, bool container, CancellationToken cancellationToken)
    {
        var (layout, terminal, output) = (context.Layout, context.Terminal, context.Output);
        var env = File.Exists(layout.RelayEnv) ? EnvFile.Load(layout.RelayEnv) : Template(layout);

        if (!File.Exists(layout.CorrelationKey))
        {
            PrivateFiles.Write(layout.CorrelationKey, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "\n");
            await output.WriteLineAsync($"Chave HMAC gerada: {layout.CorrelationKey}");
        }

        env.Set($"{Key}DryRun", "false");
        env.Set($"{Key}CorrelationKeyFile", layout.CorrelationKey);
        await ConfigureTeamsAsync(context, env, cancellationToken);
        await ConfigureAgentsAsync(context, env, container, cancellationToken);

        var defaultRoot = Directory.Exists(Path.Combine(layout.Home, "projetos")) ? Path.Combine(layout.Home, "projetos") : layout.Home;
        var root = terminal.Ask("PROJECTS_DIR", "Pasta de projetos onde /nova pode criar sessões", defaultRoot,
            path => Path.IsPathFullyQualified(path) && Directory.Exists(path) ? null : "Informe uma pasta existente, com caminho absoluto.");
        env.Set($"{Key}Sessions__AllowedRoots__0", SetupCommands.RealPath(root));

        if (!container && Environment.GetEnvironmentVariable("HTTPS_PROXY") is { Length: > 0 } && !File.Exists(layout.ProxyEnv)
            && terminal.Confirm("PROXY", $"Gravar o proxy deste terminal (HTTPS_PROXY, HTTP_PROXY, NO_PROXY) em {layout.ProxyEnv} para o serviço?", defaultValue: true))
        {
            var proxy = EnvFile.Empty();
            foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY" })
            {
                if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                    proxy.Set(name, value);
            }

            PrivateFiles.Write(layout.ProxyEnv, proxy.ToString());
        }

        PrivateFiles.Write(layout.RelayEnv, env.ToString());
        await output.WriteLineAsync($"Configuração gravada em {layout.RelayEnv}.");
    }

    private static async Task ConfigureTeamsAsync(SetupContext context, EnvFile env, CancellationToken cancellationToken)
    {
        var (layout, terminal, output) = (context.Layout, context.Terminal, context.Output);
        await output.WriteLineAsync($"""

            Canal Microsoft Teams. Crie antes o Workflow (gatilho de webhook, cartão que aguarda resposta,
            ramo relay.kind = info e cartão de composição): {TeamsGuide}
            """);

        Uri url;
        if (File.Exists(layout.WorkflowUrl) && terminal.Confirm("KEEP_WORKFLOW_URL", $"Manter a URL do Workflow já gravada em {layout.WorkflowUrl}?", defaultValue: true))
        {
            url = new Uri((await File.ReadAllTextAsync(layout.WorkflowUrl, cancellationToken)).Trim());
        }
        else
        {
            url = new Uri(terminal.AskSecret("WORKFLOW_URL", "URL do gatilho do Workflow", ValidateWorkflowUrl));
            PrivateFiles.Write(layout.WorkflowUrl, url.AbsoluteUri + "\n");
        }

        env.Set($"{Key}Workflow__WebhookUrlFile", layout.WorkflowUrl);
        env.Set($"{Key}Workflow__AllowedHost", url.Host);
        if (url.Query.Contains("sig=", StringComparison.Ordinal))
        {
            env.Set($"{Key}Workflow__AuthMode", WorkflowAuthModes.UrlSecret);
        }
        else
        {
            await output.WriteLineAsync("A URL não tem sig=: o gatilho exige bearer (token de ~1 h, sem renovação automática). Para operação contínua, prefira o gatilho Anyone com url-secret.");
            var token = terminal.Ask("BEARER_TOKEN_FILE", "Arquivo chmod 600 com o bearer", Path.Combine(layout.ConfigDirectory, "workflow.bearer"),
                path => File.Exists(path) && PrivateFiles.IsPrivate(path) ? null : "O arquivo precisa existir com chmod 600.");
            env.Set($"{Key}Workflow__AuthMode", WorkflowAuthModes.Bearer);
            env.Set($"{Key}Workflow__BearerTokenFile", token);
        }

        env.Set($"{Key}Workflow__InfoBranch", Bool(terminal.Confirm("INFO_BRANCH", "O Workflow tem o ramo relay.kind = info (avisos e respostas, tutorial 4.4)?", defaultValue: true)));
        env.Set($"{Key}Workflow__Composer", Bool(terminal.Confirm("COMPOSER", "O Workflow tem o cartão de composição (conversa e comandos, tutorial 4.4.1)?", defaultValue: true)));

        var (objectId, tenantId) = await EntraDefaultsAsync(context, env, cancellationToken);
        env.Set($"{Key}Responder__AllowedObjectId", terminal.Ask("OBJECT_ID", "Object ID Entra de quem pode responder", objectId, ValidateGuid));
        env.Set($"{Key}Responder__AllowedTenantId", terminal.Ask("TENANT_ID", "Tenant ID Entra", tenantId, ValidateGuid));
    }

    private static async Task ConfigureAgentsAsync(SetupContext context, EnvFile env, bool container, CancellationToken cancellationToken)
    {
        var (terminal, output, runner) = (context.Terminal, context.Output, context.Runner);
        await output.WriteLineAsync("\nAgentes.");
        List<(string Name, string Type, string? Command)> agents = [];

        var claude = runner.Find("claude");
        var claudeVersion = claude is null ? null : (await runner.RunAsync(claude, ["--version"], cancellationToken)).Output.Trim();
        if (terminal.Confirm("AGENT_CLAUDE", claude is null
                ? "Ligar sessões do Claude Code? (claude não encontrado no PATH)"
                : $"Ligar sessões do Claude Code ({claudeVersion})?", defaultValue: claude is not null))
            agents.Add(("claude", SourceTypes.ClaudeCode, null));

        if (terminal.Confirm("AGENT_TERMINAL", "Ligar o modo ausente para sessões abertas no terminal (hooks do Claude Code)?", defaultValue: false))
            agents.Add(("terminal", SourceTypes.ClaudeHooks, null));

        var copilot = runner.Find("copilot");
        if (terminal.Confirm("AGENT_COPILOT", copilot is null
                ? "Ligar sessões do Copilot CLI? (copilot não encontrado no PATH)"
                : "Ligar sessões do Copilot CLI (copilot --acp)?", defaultValue: false))
            agents.Add(("copilot", SourceTypes.Acp, AcpOptions.DefaultCommand));

        if (agents.Count == 0)
            throw new InvalidOperationException("Escolha ao menos um agente. O Agent Host do VS Code é configurado à mão: docs/agentes/vscode-agent-host.md.");

        if (container && claude is null && agents.Any(agent => agent.Type == SourceTypes.ClaudeCode))
            throw new InvalidOperationException("No modo container, o binário do Claude Code do host é montado na imagem: instale e autentique o claude antes.");

        _ = env.RemoveWithPrefix($"{Key}Agents__");
        _ = env.RemoveWithPrefix($"{Key}Sources__");
        for (var index = 0; index < agents.Count; index++)
        {
            env.Set($"{Key}Agents__{index}__Name", agents[index].Name);
            env.Set($"{Key}Agents__{index}__Type", agents[index].Type);
            if (agents[index].Command is { } command)
                env.Set($"{Key}Agents__{index}__Command", command);
        }
    }

    /// <summary>Prova o canal com um cartão sintético e, se pedido, o Claude Code numa pasta.</summary>
    private static async Task<bool> ProbeAsync(SetupContext context, RelayOptions options, CancellationToken cancellationToken)
    {
        var (layout, terminal, output) = (context.Layout, context.Terminal, context.Output);
        if (terminal.Confirm("PROBE_TEAMS", "Enviar agora um cartão de teste ao Teams? (responda Aprovar ou Negar no Teams)", defaultValue: true))
        {
            using var host = TeamsProbeCommand.CreateBuilder([PocketRelayServiceRegistration.EnvFileSwitch, layout.RelayEnv]).Build();
            var result = await TeamsProbeCommand.RunAsync(host.Services, output, context.Error, cancellationToken);
            if (result != 0 && !terminal.Confirm("CONTINUE_WITHOUT_PROBE", "O teste do Teams não passou. Continuar mesmo assim?", defaultValue: false))
                return false;
        }

        if (options.EffectiveAgents().Any(agent => agent.Enabled && agent.Type == SourceTypes.ClaudeCode)
            && terminal.Confirm("PROBE_CLAUDE", "Testar o Claude Code numa pasta? (custa um turno do modelo; a permissão é recusada)", defaultValue: false))
        {
            var folder = terminal.Ask("PROBE_FOLDER", "Pasta de teste", options.Sessions.AllowedRoots.FirstOrDefault() ?? layout.Home,
                path => Directory.Exists(path) ? null : "Informe uma pasta existente.");
            var result = await ClaudeProbeCommand.RunAsync([ClaudeProbeCommand.Switch, folder, PocketRelayServiceRegistration.EnvFileSwitch, layout.RelayEnv], output, context.Error, cancellationToken);
            if (result != 0 && !terminal.Confirm("CONTINUE_WITHOUT_CLAUDE", "O teste do Claude Code não passou. Continuar mesmo assim?", defaultValue: false))
                return false;
        }

        return true;
    }

    /// <summary><c>~/.local/bin/pocket-relay</c> e, com o modo ausente, o cliente, os hooks e o channel do Claude Code.</summary>
    private static async Task InstallCommandLinksAsync(SetupContext context, RelayOptions options, CancellationToken cancellationToken)
    {
        var (layout, output) = (context.Layout, context.Output);
        PrivateFiles.ReplaceSymbolicLink(Path.Combine(layout.BinDirectory, InstallLayout.CommandLink), Path.Combine("..", "lib", "pocketrelay", "current", InstallLayout.HostExecutable));
        await output.WriteLineAsync($"Comando: {Path.Combine(layout.BinDirectory, InstallLayout.CommandLink)} (pocket-relay doctor, upgrade, uninstall...).");

        if (!options.EffectiveAgents().Any(agent => agent.Enabled && agent.Type == SourceTypes.ClaudeHooks))
            return;

        PrivateFiles.ReplaceSymbolicLink(Path.Combine(layout.BinDirectory, InstallLayout.HookExecutable), Path.Combine("..", "lib", "pocketrelay", "current", InstallLayout.HookExecutable));
        await InstallClaudeHooksAsync(context, options);
        await ClaudeChannelRegistration.RegisterAsync(context, cancellationToken);
    }

    private static async Task InstallClaudeHooksAsync(SetupContext context, RelayOptions options)
    {
        var (layout, terminal, output) = (context.Layout, context.Terminal, context.Output);
        var settings = ClaudeHookSettings.Load(layout.ClaudeSettings);
        if (ClaudeHookSettings.HasHooks(settings))
        {
            await output.WriteLineAsync($"Hooks do pocket-relay-hook já registrados em {layout.ClaudeSettings}.");
            return;
        }

        if (!terminal.Confirm("CLAUDE_HOOKS", $"Registrar os hooks PermissionRequest, Notification e Stop em {layout.ClaudeSettings}? (os outros hooks ficam como estão)", defaultValue: true))
        {
            await output.WriteLineAsync("Hooks não registrados: veja docs/agentes/claude-code.md, passo 3.");
            return;
        }

        if (File.Exists(layout.ClaudeSettings))
            await output.WriteLineAsync($"Cópia de segurança: {PrivateFiles.Backup(layout.ClaudeSettings, context.Time.GetUtcNow())}");

        var changed = ClaudeHookSettings.Merge(settings, options.RequestTimeToLive);
        PrivateFiles.Write(layout.ClaudeSettings, ClaudeHookSettings.Serialize(settings));
        await output.WriteLineAsync($"Hooks registrados: {string.Join(", ", changed)}. Antes de sair, envie /ausente no Teams.");
    }

    private static async Task<bool?> StartServiceAsync(SetupContext context, CancellationToken cancellationToken)
    {
        var (service, terminal, output) = (context.Service, context.Terminal, context.Output);
        if (!service.HasSystemctl)
            throw new InvalidOperationException("systemctl não encontrado. Sem systemd de usuário, use o modo container (docs/container.md).");

        if (context.Container.IsConfigured || context.Quadlet.IsInstalled)
            await output.WriteLineAsync($"Atenção: existe {context.Layout.ContainerEnv}; não rode o container junto com o serviço (disputariam o mesmo cartão).");

        if (!terminal.Confirm("START", "Instalar e iniciar o serviço de usuário pocket-relay.service agora?", defaultValue: true))
        {
            await output.WriteLineAsync("Serviço não iniciado. Depois: pocket-relay setup (ou systemctl --user enable --now pocket-relay.service, com a unidade instalada).");
            return false;
        }

        await service.InstallUnitAsync(cancellationToken);
        var enabled = await service.EnableAsync(cancellationToken);
        if (!enabled.Succeeded)
            throw new InvalidOperationException($"systemctl enable falhou: {enabled.Error.Trim()}");

        // restart inicia o serviço parado e reinicia o que já rodava, para valer a configuração nova.
        var offset = service.LogOffset();
        var restarted = await service.RestartAsync(cancellationToken);
        if (!restarted.Succeeded)
            throw new InvalidOperationException($"systemctl restart falhou: {restarted.Error.Trim()}");

        var (started, log) = await service.WaitForStartAsync(offset, context.StartTimeout, cancellationToken);
        if (!started)
        {
            await context.Error.WriteLineAsync($"O serviço não registrou \"Relay iniciado\" em {context.StartTimeout.TotalSeconds:0} s. Últimas linhas de {context.Layout.LogFile}:\n{log}");
            return null;
        }

        await output.WriteLineAsync($"Serviço ativo: {log.Split('\n').LastOrDefault(line => line.Contains("Relay iniciado", StringComparison.Ordinal))?.Trim()}");
        await EnsureLingerAsync(context, cancellationToken);
        return true;
    }

    private static async Task<bool?> StartContainerAsync(SetupContext context, RelayOptions options, CancellationToken cancellationToken)
    {
        var (layout, terminal, output, runner) = (context.Layout, context.Terminal, context.Output, context.Runner);
        var compose = context.Container;
        var (uid, gid) = await SetupCommands.UserIdsAsync(runner, cancellationToken);
        var claude = runner.Find("claude");
        var env = File.Exists(layout.ContainerEnv) ? EnvFile.Load(layout.ContainerEnv) : EnvFile.Empty();
        env.Set("RELAY_UID", uid);
        env.Set("RELAY_GID", gid);
        env.Set("RELAY_CONFIG_DIR", layout.ConfigDirectory);
        env.Set("RELAY_DATA_DIR", layout.DataDirectory);
        env.Set("RELAY_PROJECTS_DIR", options.Sessions.AllowedRoots.FirstOrDefault() ?? layout.Home);
        env.Set("RELAY_CLAUDE_DIR", Path.Combine(layout.Home, ".claude"));
        if (claude is not null)
            env.Set("RELAY_CLAUDE_BIN", RealFile(claude));

        env.Set("RELAY_IMAGE_TAG", layout.CurrentVersion() ?? ProductVersion.Current);
        foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY" })
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                env.Set(name, value);
        }

        if (options.EffectiveAgents().Any(agent => agent.Enabled && agent.Type == SourceTypes.ClaudeHooks))
        {
            var hooks = Path.GetDirectoryName(HookOptions.DefaultSocketPath())!;
            PrivateFiles.EnsureDirectory(hooks);
            env.Set(ContainerCompose.HooksDirectoryKey, hooks);
        }

        if (options.EffectiveAgents().Any(agent => agent.Enabled && agent.Type == SourceTypes.Acp && agent.CommandLine()[0] == "copilot")
            && runner.Find("copilot") is { } copilot)
        {
            env.Set(QuadletContainer.CopilotBinaryKey, RealFile(copilot));
            env.Set(QuadletContainer.CopilotDirectoryKey, Path.Combine(layout.Home, ".copilot"));
            PrivateFiles.EnsureDirectory(Path.Combine(layout.Home, ".copilot"));
        }

        PrivateFiles.EnsureDirectory(Path.Combine(layout.DataDirectory, "home"));
        PrivateFiles.Write(layout.ContainerEnv, env.ToString());
        await output.WriteLineAsync($"Variáveis do container em {layout.ContainerEnv}.");

        var engine = compose.Engine() ?? throw new InvalidOperationException("Nem podman nem docker encontrados no PATH.");

        if (context.Service.IsInstalled)
            await output.WriteLineAsync("Atenção: o serviço pocket-relay.service também está instalado; não rode os dois juntos (pocket-relay uninstall remove o serviço).");

        if (engine == "podman" && await context.Quadlet.IsSupportedAsync(cancellationToken))
            return await StartQuadletAsync(context, cancellationToken);

        if (engine == "podman")
            await output.WriteLineAsync($"Podman {(await context.Quadlet.PodmanVersionAsync(cancellationToken))?.ToString() ?? "?"} sem Quadlet com healthcheck (exige {QuadletContainer.MinimumPodman}+ e systemd de usuário): usando o compose.");

        await output.WriteLineAsync($"Função para o ~/.bashrc (operação do dia a dia, docs/container.md):\n  {compose.ShellFunction(engine)}");
        if (!terminal.Confirm("START", $"Montar a imagem e subir o container agora ({engine} compose up -d --build)?", defaultValue: true))
            return false;

        var result = await compose.RunAsync(cancellationToken, "up", "-d", "--build");
        if (!result.Succeeded)
        {
            await context.Error.WriteLineAsync($"{engine} compose falhou (código {result.ExitCode}).");
            return null;
        }

        return true;
    }

    /// <summary>Monta a imagem, gera o Quadlet e inicia o <c>pocketrelay.service</c>, com linger para subir no boot.</summary>
    private static async Task<bool?> StartQuadletAsync(SetupContext context, CancellationToken cancellationToken)
    {
        var (layout, terminal, output) = (context.Layout, context.Terminal, context.Output);
        var quadlet = context.Quadlet;
        if (!terminal.Confirm("START", $"Montar a imagem e iniciar o serviço {QuadletContainer.UnitName} (Quadlet do Podman, com healthcheck) agora?", defaultValue: true))
        {
            await quadlet.WriteAsync(EnvFile.Load(layout.ContainerEnv), cancellationToken);
            await output.WriteLineAsync($"Quadlet gravado em {layout.QuadletFile}. Para iniciar: systemctl --user start {QuadletContainer.UnitName}");
            return false;
        }

        var (started, error) = await quadlet.DeployAsync(layout.CurrentVersion() ?? ProductVersion.Current, cancellationToken);
        if (!started)
        {
            await context.Error.WriteLineAsync(error);
            return null;
        }

        await output.WriteLineAsync($"Serviço {QuadletContainer.UnitName} ativo e saudável ({layout.QuadletFile}). Log: podman logs -f pocketrelay");
        await EnsureLingerAsync(context, cancellationToken);
        return true;
    }

    private static async Task EnsureLingerAsync(SetupContext context, CancellationToken cancellationToken)
    {
        var service = context.Service;
        if (await service.HasLingerAsync(cancellationToken))
            return;

        var linger = await service.EnableLingerAsync(cancellationToken);
        await context.Output.WriteLineAsync(linger.Succeeded
            ? "Linger ligado: o serviço sobe no boot, sem login."
            : "Linger não foi ligado (o sistema pode exigir um administrador: loginctl enable-linger <usuário>). Sem ele, o serviço roda enquanto você tiver uma sessão aberta.");
    }

    private static string RealFile(string path) =>
        File.Exists(path) ? new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path : path;

    private static EnvFile Template(InstallLayout layout)
    {
        var example = Path.Combine(layout.CurrentDirectory() ?? layout.PackageDirectory, "relay.env.example");
        if (!File.Exists(example))
            return EnvFile.Empty();

        // O exemplo traz agentes e marcadores <...> ativos; o assistente define os seus.
        var env = EnvFile.Load(example);
        _ = env.RemoveWithPrefix($"{Key}Agents__");
        return env;
    }

    private static async Task<(string? ObjectId, string? TenantId)> EntraDefaultsAsync(SetupContext context, EnvFile env, CancellationToken cancellationToken)
    {
        var objectId = Usable(env.Get($"{Key}Responder__AllowedObjectId"));
        var tenantId = Usable(env.Get($"{Key}Responder__AllowedTenantId"));
        // Só no assistente interativo: no modo --answers, os IDs vêm do arquivo de respostas.
        if ((objectId is null || tenantId is null) && context.Terminal is ConsoleSetupTerminal && context.Runner.Find("az") is { } az)
        {
            objectId ??= Usable((await context.Runner.RunAsync(az, ["ad", "signed-in-user", "show", "--query", "id", "-o", "tsv"], cancellationToken)).Output.Trim());
            tenantId ??= Usable((await context.Runner.RunAsync(az, ["account", "show", "--query", "tenantId", "-o", "tsv"], cancellationToken)).Output.Trim());
            if (objectId is not null || tenantId is not null)
                await context.Output.WriteLineAsync("IDs Entra sugeridos pelo Azure CLI (az) logado; confira antes de aceitar.");
        }

        return (objectId, tenantId);
    }

    private static string? Usable(string? value) => value is { Length: > 0 } && ValidateGuid(value) is null ? value : null;

    internal static string? ValidateGuid(string value) => Guid.TryParse(value, out _) ? null : "Informe um GUID (ex.: 11111111-2222-3333-4444-555555555555).";

    internal static string? ValidateWorkflowUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps && url.Host.Length > 0
            ? null
            : "Informe a URL HTTPS completa do gatilho, copiada do Power Automate.";

    private static string Bool(bool value) => value ? "true" : "false";
}
