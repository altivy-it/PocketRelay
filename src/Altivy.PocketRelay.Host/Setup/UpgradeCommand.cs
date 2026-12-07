namespace Altivy.PocketRelay.Host.Setup;

/// <summary>
/// <c>upgrade [versão]</c> e <c>rollback [versão]</c>: trocam a versão ativa. O upgrade só ativa um
/// pacote com SHA-256 (e, com o <c>gh</c>, atestação) conferido; depois de trocar, reinicia o
/// serviço ou recria o container e, se o Relay não iniciar, volta sozinho para a versão anterior.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class UpgradeCommand
{
    public static async Task<int> RunAsync(string? requested, SetupContext context, CancellationToken cancellationToken)
    {
        var current = context.Layout.CurrentVersion() ?? throw new InvalidOperationException("Nenhuma versão ativa em ~/.local/lib/pocketrelay/current: rode o setup primeiro.");
        var release = await context.Releases.GetAsync(requested is null ? null : $"v{ProductVersion.Strip(requested)}", cancellationToken);
        var comparison = ProductVersion.Compare(release.Version, current);
        if (comparison == 0)
        {
            await context.Output.WriteLineAsync($"A versão ativa já é a {current}.");
            return 0;
        }

        if (comparison < 0 && requested is null)
        {
            await context.Output.WriteLineAsync($"A versão ativa ({current}) é mais nova que a última estável ({release.Version}). Nada a atualizar.");
            return 0;
        }

        EnsureManaged(context, release.Version);
        var verb = comparison > 0 ? "Atualizar" : "Voltar";
        if (!context.Terminal.Confirm("UPGRADE", $"{verb} de {current} para {release.Version}?", defaultValue: true))
            return 0;

        var version = await context.Installer.InstallReleaseAsync(release, ProductVersion.Rid, cancellationToken);
        return await SwitchAsync(context, current, version, cancellationToken);
    }

    public static async Task<int> RollbackAsync(string? requested, SetupContext context, CancellationToken cancellationToken)
    {
        var current = context.Layout.CurrentVersion() ?? throw new InvalidOperationException("Nenhuma versão ativa em ~/.local/lib/pocketrelay/current.");
        var others = context.Layout.InstalledVersions().Where(version => version != current).ToList();
        var target = requested is not null
            ? others.FirstOrDefault(version => version == ProductVersion.Strip(requested)) ?? throw new InvalidOperationException($"Versão {requested} não está instalada. Instaladas: {string.Join(", ", others)}.")
            : others.FirstOrDefault(version => ProductVersion.Compare(version, current) < 0) ?? others.FirstOrDefault();
        if (target is null)
        {
            await context.Error.WriteLineAsync("Nenhuma outra versão instalada para voltar.");
            return 1;
        }

        EnsureManaged(context, target);
        if (!context.Terminal.Confirm("ROLLBACK", $"Voltar de {current} para {target}?", defaultValue: true))
            return 0;

        return await SwitchAsync(context, current, target, cancellationToken);
    }

    /// <summary>A versão tem os subcomandos de instalação (é a mínima ou mais nova, em ordem SemVer).</summary>
    internal static bool IsManaged(string version, string minimum) => ProductVersion.Compare(version, minimum) >= 0;

    private static void EnsureManaged(SetupContext context, string version)
    {
        if (!IsManaged(version, context.MinimumManagedVersion))
        {
            throw new InvalidOperationException(
                $"A versão {version} é anterior ao instalador ({context.MinimumManagedVersion}) e não tem upgrade nem rollback. "
                + "Instale-a à mão (docs/instalacao.md), sem o pocket-relay.");
        }
    }

    /// <summary>Ativa <paramref name="to"/>, reinicia e confere; sem início, volta para <paramref name="from"/>.</summary>
    private static async Task<int> SwitchAsync(SetupContext context, string from, string to, CancellationToken cancellationToken)
    {
        context.Installer.Activate(to);
        await context.Output.WriteLineAsync($"Versão ativa: {to}.");
        var (fromDirectory, toDirectory) = (context.Layout.VersionDirectory(from), context.Layout.VersionDirectory(to));
        if (await context.Service.RefreshUnitAsync(fromDirectory, toDirectory, cancellationToken))
            await context.Output.WriteLineAsync($"Unidade {InstallLayout.UnitName} atualizada com a da versão {to}.");

        if (await RestartAsync(context, to, cancellationToken))
            return 0;

        await context.Error.WriteLineAsync($"O Relay {to} não iniciou; voltando para {from}.");
        context.Installer.Activate(from);
        _ = await context.Service.RefreshUnitAsync(toDirectory, fromDirectory, cancellationToken);
        if (!await RestartAsync(context, from, cancellationToken))
            await context.Error.WriteLineAsync($"A versão {from} também não iniciou. Rode: pocket-relay doctor");

        return 1;
    }

    private static async Task<bool> RestartAsync(SetupContext context, string version, CancellationToken cancellationToken)
    {
        var service = context.Service;
        if (service.IsInstalled && service.HasSystemctl)
        {
            var offset = service.LogOffset();
            var restart = await service.RestartAsync(cancellationToken);
            if (!restart.Succeeded)
            {
                await context.Error.WriteLineAsync($"systemctl restart falhou: {restart.Error.Trim()}");
                return false;
            }

            var (started, log) = await service.WaitForStartAsync(offset, context.StartTimeout, cancellationToken);
            if (!started)
                await context.Error.WriteLineAsync(log);
            else
                await context.Output.WriteLineAsync($"Serviço reiniciado com a versão {version}.");

            return started;
        }

        if (context.Quadlet.IsInstalled)
        {
            var (started, error) = await context.Quadlet.DeployAsync(version, cancellationToken);
            if (!started)
                await context.Error.WriteLineAsync(error);
            else
                await context.Output.WriteLineAsync($"Container reiniciado com a versão {version} ({QuadletContainer.UnitName}, saudável).");

            return started;
        }

        if (context.Container.IsConfigured)
        {
            var env = EnvFile.Load(context.Layout.ContainerEnv);
            env.Set("RELAY_IMAGE_TAG", version);
            PrivateFiles.Write(context.Layout.ContainerEnv, env.ToString());
            return (await context.Container.RunAsync(cancellationToken, "up", "-d", "--build")).Succeeded;
        }

        await context.Output.WriteLineAsync("Nem serviço nem container instalados: a versão foi só ativada.");
        return true;
    }
}

/// <summary>
/// <c>uninstall [--purge]</c>: para e remove o serviço (ou o container), os links em
/// <c>~/.local/bin</c>, os hooks do Pocket Relay no Claude Code e as versões instaladas. Configuração,
/// banco e log só são apagados com <c>--purge</c> e confirmação; as conversas em <c>~/.claude</c> ficam.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class UninstallCommand
{
    public const string PurgeSwitch = "--purge";

    public static async Task<int> RunAsync(bool purge, SetupContext context, CancellationToken cancellationToken)
    {
        var (layout, terminal, output) = (context.Layout, context.Terminal, context.Output);
        if (!terminal.Confirm("UNINSTALL", $"Remover o Pocket Relay (serviço ou container, {layout.LibraryDirectory} e os links em {layout.BinDirectory})?", defaultValue: false))
        {
            await output.WriteLineAsync("Nada foi removido.");
            return 0;
        }

        purge = purge && terminal.Confirm("PURGE",
            $"Apagar também {layout.ConfigDirectory}, {layout.DataDirectory} e {layout.StateDirectory}? (secrets, sessões e log; as conversas em ~/.claude ficam)",
            defaultValue: false);

        var service = context.Service;
        if (service.IsInstalled && service.HasSystemctl)
        {
            _ = await service.DisableNowAsync(cancellationToken);
            await service.RemoveUnitAsync(cancellationToken);
            await output.WriteLineAsync($"Serviço {InstallLayout.UnitName} parado e removido.");
        }

        if (context.Quadlet.IsInstalled)
        {
            await context.Quadlet.RemoveAsync(cancellationToken);
            await output.WriteLineAsync($"Serviço {QuadletContainer.UnitName} parado e Quadlet removido (a imagem local fica; remova com podman rmi).");
        }
        else if (context.Container.IsConfigured && context.Container.Engine() is not null && layout.CurrentDirectory() is not null)
        {
            _ = await context.Container.RunAsync(cancellationToken, "down");
            await output.WriteLineAsync("Container pocketrelay removido (a imagem local fica; remova com podman/docker rmi).");
        }

        var settings = ClaudeHookSettings.Load(layout.ClaudeSettings);
        if (ClaudeHookSettings.HasHooks(settings)
            && terminal.Confirm("REMOVE_CLAUDE_HOOKS", $"Remover os hooks do pocket-relay-hook de {layout.ClaudeSettings}? (os outros ficam)", defaultValue: true))
        {
            _ = PrivateFiles.Backup(layout.ClaudeSettings, context.Time.GetUtcNow());
            _ = ClaudeHookSettings.Remove(settings);
            PrivateFiles.Write(layout.ClaudeSettings, ClaudeHookSettings.Serialize(settings));
            await output.WriteLineAsync("Hooks do Pocket Relay removidos do Claude Code.");
        }

        await ClaudeChannelRegistration.RemoveAsync(context, cancellationToken);

        foreach (var name in new[] { InstallLayout.CommandLink, InstallLayout.HookExecutable })
        {
            var link = new FileInfo(Path.Combine(layout.BinDirectory, name));
            if (link.LinkTarget?.Contains("pocketrelay", StringComparison.Ordinal) == true)
                link.Delete();
        }

        if (Directory.Exists(layout.LibraryDirectory))
            Directory.Delete(layout.LibraryDirectory, recursive: true);

        await output.WriteLineAsync($"Aplicação removida ({layout.LibraryDirectory}).");
        if (purge)
        {
            foreach (var folder in new[] { layout.ConfigDirectory, layout.DataDirectory, layout.StateDirectory })
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }

            await output.WriteLineAsync("Configuração, banco e log apagados.");
        }
        else
        {
            await output.WriteLineAsync($"Configuração ({layout.ConfigDirectory}), banco e log mantidos; apague com uninstall --purge.");
        }

        return 0;
    }
}
