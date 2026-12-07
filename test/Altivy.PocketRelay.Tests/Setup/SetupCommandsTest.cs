using Altivy.PocketRelay.Host.Setup;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Setup;

/// <summary>
/// Subcomandos de instalação de ponta a ponta num HOME temporário: o pacote é copiado, a
/// configuração gravada e validada, e systemd, loginctl e o Claude Code são dublês.
/// </summary>
[Trait("Category", "Unit")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class SetupCommandsTest : IDisposable
{
    private readonly SetupSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private InstallLayout Layout => _sandbox.Layout;

    [Fact]
    public async Task SetupInstallsConfiguresAndStartsTheService()
    {
        (await RunAsync(["setup"], _sandbox.ServiceAnswers())).ShouldBe(0, _sandbox.Error.ToString());

        Layout.CurrentVersion().ShouldBe(ProductVersion.Current);
        File.Exists(Path.Combine(Layout.VersionDirectory(ProductVersion.Current), InstallLayout.HostExecutable)).ShouldBeTrue();
        new FileInfo(Path.Combine(Layout.BinDirectory, InstallLayout.CommandLink)).LinkTarget.ShouldBe("../lib/pocketrelay/current/Altivy.PocketRelay.Host");

        var env = EnvFile.Load(Layout.RelayEnv);
        env.Get("RELAY_Relay__DryRun").ShouldBe("false");
        env.Get("RELAY_Relay__Workflow__AllowedHost").ShouldBe("prod-01.example.test");
        env.Get("RELAY_Relay__Workflow__AuthMode").ShouldBe("url-secret");
        env.Get("RELAY_Relay__Responder__AllowedObjectId").ShouldBe(TestData.ObjectId);
        env.Get("RELAY_Relay__Agents__0__Type").ShouldBe("claude-code");
        env.Get("RELAY_Relay__Sessions__AllowedRoots__0").ShouldBe(_sandbox.Projects);
        env.ToString().ShouldStartWith("# Exemplo comentado");
        env.ToString().ShouldNotContain("segredo");

        foreach (var secret in new[] { Layout.RelayEnv, Layout.CorrelationKey, Layout.WorkflowUrl, Layout.UnitFile })
            File.GetUnixFileMode(secret).ShouldBe(PrivateFiles.PrivateFile, secret);

        (await File.ReadAllTextAsync(Layout.WorkflowUrl)).ShouldContain("sig=segredo");
        Convert.FromBase64String((await File.ReadAllTextAsync(Layout.CorrelationKey)).Trim()).Length.ShouldBe(32);
        _sandbox.Runner.Calls.ShouldContain("systemctl --user enable pocket-relay.service");
        _sandbox.Runner.Calls.ShouldContain("systemctl --user restart pocket-relay.service");
        _sandbox.Output.ToString().ShouldContain("Serviço ativo");
        _sandbox.Output.ToString().ShouldNotContain("segredo");
    }

    [Fact]
    public async Task SetupAgainKeepsExistingConfigurationUnlessAsked()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        var before = await File.ReadAllTextAsync(Layout.RelayEnv);
        var key = await File.ReadAllTextAsync(Layout.CorrelationKey);

        (await RunAsync(["setup"], new Dictionary<string, string> { ["POCKETRELAY_PROBE_TEAMS"] = "false" }, InstalledLayout())).ShouldBe(0, _sandbox.Error.ToString());

        (await File.ReadAllTextAsync(Layout.RelayEnv)).ShouldBe(before);
        (await File.ReadAllTextAsync(Layout.CorrelationKey)).ShouldBe(key);
        Directory.GetFiles(Layout.ConfigDirectory, "relay.env.bak-*").ShouldBeEmpty();
    }

    [Fact]
    public async Task SetupStopsOnInvalidConfigurationWithoutStartingTheService()
    {
        var answers = _sandbox.ServiceAnswers();
        answers["POCKETRELAY_AGENT_CLAUDE"] = "false";

        (await RunAsync(["setup"], answers)).ShouldBe(1);

        _sandbox.Error.ToString().ShouldContain("Escolha ao menos um agente");
        _sandbox.Runner.Calls.ShouldNotContain(call => call.Contains("enable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SetupWithTerminalHooksRegistersClientAndClaudeSettings()
    {
        var answers = _sandbox.ServiceAnswers();
        answers["POCKETRELAY_AGENT_TERMINAL"] = "true";
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Layout.ClaudeSettings)!);
        await File.WriteAllTextAsync(Layout.ClaudeSettings, """{"model":"sonnet"}""");

        (await RunAsync(["setup"], answers)).ShouldBe(0, _sandbox.Error.ToString());

        new FileInfo(Path.Combine(Layout.BinDirectory, InstallLayout.HookExecutable)).LinkTarget.ShouldBe("../lib/pocketrelay/current/pocket-relay-hook");
        var settings = await File.ReadAllTextAsync(Layout.ClaudeSettings);
        settings.ShouldContain("pocket-relay-hook");
        settings.ShouldContain("\"model\": \"sonnet\"");
        _ = Directory.GetFiles(Path.GetDirectoryName(Layout.ClaudeSettings)!, "settings.json.bak-*").ShouldHaveSingleItem();
    }

    [Fact]
    public async Task SetupWithTerminalHooksRegistersTheChannelServerOnce()
    {
        var answers = _sandbox.ServiceAnswers();
        answers["POCKETRELAY_AGENT_TERMINAL"] = "true";
        _ = _sandbox.Runner.With("claude");
        var registered = false;
        var service = _sandbox.Runner.Handler;
        _sandbox.Runner.Handler = call => call switch
        {
            "claude mcp get pocket-relay" => new ProcessResult(registered ? 0 : 1, string.Empty, string.Empty),
            _ when call.StartsWith("claude mcp add", StringComparison.Ordinal) => Registered(),
            _ => service(call),
        };

        (await RunAsync(["setup"], answers)).ShouldBe(0, _sandbox.Error.ToString());

        _sandbox.Runner.Calls.ShouldContain($"claude mcp add -s user pocket-relay -- {Path.Combine(Layout.BinDirectory, "pocket-relay-hook")} channel");
        _sandbox.Output.ToString().ShouldContain("--dangerously-load-development-channels server:pocket-relay");

        var yes = new Dictionary<string, string> { ["POCKETRELAY_UNINSTALL"] = "true" };
        (await RunAsync(["uninstall"], yes, InstalledLayout())).ShouldBe(0, _sandbox.Error.ToString());
        _sandbox.Runner.Calls.ShouldContain("claude mcp remove -s user pocket-relay");

        ProcessResult Registered()
        {
            registered = true;
            return new ProcessResult(0, string.Empty, string.Empty);
        }
    }

    [Fact]
    public async Task SetupInContainerModeWritesComposeVariables()
    {
        var answers = _sandbox.ServiceAnswers();
        answers["POCKETRELAY_MODE"] = "container";
        _ = _sandbox.Runner.With("podman");
        PodmanVersion("4.9.4");

        (await RunAsync(["setup"], answers)).ShouldBe(0, _sandbox.Error.ToString());

        var env = EnvFile.Load(Layout.ContainerEnv);
        env.Get("RELAY_UID").ShouldBe("1000");
        env.Get("RELAY_PROJECTS_DIR").ShouldBe(_sandbox.Projects);
        env.Get("RELAY_IMAGE_TAG").ShouldBe(ProductVersion.Current);
        File.Exists(Layout.UnitFile).ShouldBeFalse();
        _sandbox.Runner.Calls.ShouldContain(call => call.StartsWith("podman compose --env-file", StringComparison.Ordinal) && call.EndsWith("up -d --build", StringComparison.Ordinal));
        _sandbox.Output.ToString().ShouldContain("relay-compose() {");
    }

    [Fact]
    public async Task SetupWithPodmanFiveInstallsTheQuadletWithAllConnectors()
    {
        var answers = _sandbox.ServiceAnswers();
        answers["POCKETRELAY_MODE"] = "container";
        answers["POCKETRELAY_AGENT_COPILOT"] = "true";
        _ = _sandbox.Runner.With("podman", "copilot");
        PodmanVersion("5.8.2");

        (await RunAsync(["setup"], answers)).ShouldBe(0, _sandbox.Error.ToString());

        var quadlet = await File.ReadAllTextAsync(Layout.QuadletFile);
        quadlet.ShouldContain($"Image=localhost/pocketrelay:{ProductVersion.Current}");
        quadlet.ShouldContain("HealthCmd=/opt/pocketrelay/Altivy.PocketRelay.Host --health");
        quadlet.ShouldContain("Notify=healthy");
        quadlet.ShouldContain("Volume=/usr/bin/copilot:/usr/local/bin/copilot:ro");
        quadlet.ShouldContain($"Volume={_sandbox.Projects}:{_sandbox.Projects}");
        File.Exists(Layout.UnitFile).ShouldBeFalse();
        _sandbox.Runner.Calls.ShouldContain($"podman build -f container/Containerfile -t localhost/pocketrelay:{ProductVersion.Current} .");
        _sandbox.Runner.Calls.ShouldContain("systemctl --user daemon-reload");
        _sandbox.Runner.Calls.ShouldContain("systemctl --user restart pocketrelay.service");
        _sandbox.Runner.Calls.ShouldNotContain(call => call.Contains("compose", StringComparison.Ordinal));
        EnvFile.Load(Layout.ContainerEnv).Get(QuadletContainer.CopilotDirectoryKey).ShouldBe(Path.Combine(Layout.Home, ".copilot"));
    }

    [Fact]
    public async Task QuadletUpgradeRebuildsTheImageAndUninstallRemovesIt()
    {
        var answers = _sandbox.ServiceAnswers();
        answers["POCKETRELAY_MODE"] = "container";
        _ = _sandbox.Runner.With("podman");
        PodmanVersion("5.8.2");
        _ = await RunAsync(["setup"], answers);
        _ = _sandbox.Releases.Publish("9.0.0");

        (await RunAsync(["upgrade"], null, InstalledLayout())).ShouldBe(0, _sandbox.Error.ToString());

        _sandbox.Runner.Calls.ShouldContain("podman build -f container/Containerfile -t localhost/pocketrelay:9.0.0 .");
        (await File.ReadAllTextAsync(Layout.QuadletFile)).ShouldContain("Image=localhost/pocketrelay:9.0.0");
        EnvFile.Load(Layout.ContainerEnv).Get("RELAY_IMAGE_TAG").ShouldBe("9.0.0");

        var yes = new Dictionary<string, string> { ["POCKETRELAY_UNINSTALL"] = "true" };
        (await RunAsync(["uninstall"], yes, InstalledLayout())).ShouldBe(0, _sandbox.Error.ToString());
        File.Exists(Layout.QuadletFile).ShouldBeFalse();
        _sandbox.Runner.Calls.ShouldContain("systemctl --user stop pocketrelay.service");
    }

    [Fact]
    public async Task QuadletUpgradeRollsBackWhenTheNewVersionIsNotHealthy()
    {
        var answers = _sandbox.ServiceAnswers();
        answers["POCKETRELAY_MODE"] = "container";
        _ = _sandbox.Runner.With("podman");
        PodmanVersion("5.8.2");
        _ = await RunAsync(["setup"], answers);
        _ = _sandbox.Releases.Publish("9.0.0");
        var previous = _sandbox.Runner.Handler;
        var restarts = 0;
        _sandbox.Runner.Handler = call => call == "systemctl --user restart pocketrelay.service" && ++restarts == 1
            ? new ProcessResult(1, string.Empty, "Job failed")
            : previous(call);

        (await RunAsync(["upgrade"], null, InstalledLayout())).ShouldBe(1);

        Layout.CurrentVersion().ShouldBe(ProductVersion.Current);
        (await File.ReadAllTextAsync(Layout.QuadletFile)).ShouldContain($"Image=localhost/pocketrelay:{ProductVersion.Current}");
    }

    [Fact]
    public void QuadletQuotesValuesWithSpacesAndMountsTheHooksSocket()
    {
        var env = EnvFile.Parse("""
            RELAY_UID=1000
            RELAY_GID=1000
            RELAY_CONFIG_DIR=/home/ana/.config/relay
            RELAY_DATA_DIR=/home/ana/.local/share/pocketrelay
            RELAY_PROJECTS_DIR=/home/ana/meus projetos
            RELAY_CLAUDE_DIR=/home/ana/.claude
            RELAY_CLAUDE_BIN=/home/ana/.local/share/claude/versions/2.1.332
            RELAY_IMAGE_TAG=0.7.0
            RELAY_HOOKS_DIR=/run/user/1000/pocketrelay
            """);

        var quadlet = QuadletContainer.Render(env);

        quadlet.ShouldContain("Environment=\"RELAY_Relay__Sessions__AllowedRoots__0=/home/ana/meus projetos\"");
        quadlet.ShouldContain("Volume=/run/user/1000/pocketrelay:/run/pocketrelay");
        quadlet.ShouldContain("Environment=RELAY_Relay__Health__File=/var/lib/pocketrelay/health.json");
        quadlet.ShouldNotContain("copilot");
        _ = Should.Throw<InvalidOperationException>(() => QuadletContainer.Render(EnvFile.Parse("RELAY_UID=1000")));
    }

    private void PodmanVersion(string version)
    {
        var previous = _sandbox.Runner.Handler;
        _sandbox.Runner.Handler = call => call == "podman --version" ? new ProcessResult(0, $"podman version {version}", string.Empty) : previous(call);
    }

    [Fact]
    public async Task DoctorReportsAHealthyInstallation()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        _ = _sandbox.Output.GetStringBuilder().Clear();

        (await RunAsync(["doctor"], null, InstalledLayout())).ShouldBe(0, _sandbox.Output.ToString());

        _sandbox.Output.ToString().ShouldContain("Nenhum problema encontrado");
        _sandbox.Output.ToString().ShouldContain("2.1.332");
    }

    [Fact]
    public async Task DoctorFlagsSecretsReadableByOthers()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        File.SetUnixFileMode(Layout.WorkflowUrl, PrivateFiles.PrivateFile | UnixFileMode.OtherRead);

        (await RunAsync(["doctor"], null, InstalledLayout())).ShouldBe(1);

        _sandbox.Output.ToString().ShouldContain($"chmod 600 {Layout.WorkflowUrl}");
    }

    [Fact]
    public async Task UpgradeVerifiesActivatesAndRestarts()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        _ = _sandbox.Releases.Publish("9.0.0");

        (await RunAsync(["upgrade"], null, InstalledLayout())).ShouldBe(0, _sandbox.Error.ToString());

        Layout.CurrentVersion().ShouldBe("9.0.0");
        Layout.InstalledVersions().ShouldBe(["9.0.0", ProductVersion.Current]);
        var host = Path.Combine(Layout.VersionDirectory("9.0.0"), InstallLayout.HostExecutable);
        (File.GetUnixFileMode(host) & UnixFileMode.UserExecute).ShouldNotBe(UnixFileMode.None);
        _sandbox.Runner.Calls.ShouldContain("systemctl --user restart pocket-relay.service");
        _sandbox.Output.ToString().ShouldContain("atestação não foi verificada");
    }

    [Fact]
    public async Task UpgradeRefreshesThePackageUnitButKeepsACustomOne()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        var newUnit = SetupTestPackage.Unit + "UMask=0022\n";
        _ = _sandbox.Releases.Publish("9.0.0", unit: newUnit);

        (await RunAsync(["upgrade"], null, InstalledLayout())).ShouldBe(0, _sandbox.Error.ToString());

        (await File.ReadAllTextAsync(Layout.UnitFile)).ShouldBe(newUnit);
        _sandbox.Output.ToString().ShouldContain("atualizada com a da versão 9.0.0");

        const string custom = "[Service]\n# unidade do Ansible\n";
        await File.WriteAllTextAsync(Layout.UnitFile, custom);
        _ = _sandbox.Releases.Publish("9.1.0", unit: SetupTestPackage.Unit + "UMask=0002\n");
        (await RunAsync(["upgrade"], null, InstalledLayout())).ShouldBe(0, _sandbox.Error.ToString());

        (await File.ReadAllTextAsync(Layout.UnitFile)).ShouldBe(custom);
        Layout.CurrentVersion().ShouldBe("9.1.0");
    }

    [Fact]
    public async Task UpgradeRefusesAPackageWithWrongChecksum()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        _ = _sandbox.Releases.Publish("9.0.0", corruptChecksum: true);

        (await RunAsync(["upgrade"], null, InstalledLayout())).ShouldBe(1);

        _sandbox.Error.ToString().ShouldContain("SHA-256");
        Layout.CurrentVersion().ShouldBe(ProductVersion.Current);
        Layout.InstalledVersions().ShouldBe([ProductVersion.Current]);
    }

    [Fact]
    public async Task UpgradeRefusesWhenGhRejectsTheAttestation()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        _ = _sandbox.Releases.Publish("9.0.0");
        _ = _sandbox.Runner.With("gh");
        var handler = _sandbox.Runner.Handler;
        _sandbox.Runner.Handler = call => call.StartsWith("gh attestation", StringComparison.Ordinal) ? new ProcessResult(1, string.Empty, "no attestations") : handler(call);

        (await RunAsync(["upgrade"], null, InstalledLayout())).ShouldBe(1);

        _sandbox.Error.ToString().ShouldContain("atestação");
        Layout.CurrentVersion().ShouldBe(ProductVersion.Current);
    }

    [Fact]
    public async Task UpgradeWithUnauthenticatedGhWarnsAndContinues()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        _ = _sandbox.Releases.Publish("9.0.0");
        _ = _sandbox.Runner.With("gh");
        var handler = _sandbox.Runner.Handler;
        _sandbox.Runner.Handler = call => call == "gh auth status" ? new ProcessResult(1, string.Empty, "not logged in") : handler(call);

        (await RunAsync(["upgrade"], null, InstalledLayout())).ShouldBe(0, _sandbox.Error.ToString());

        _sandbox.Output.ToString().ShouldContain("gh não está autenticado");
        _sandbox.Runner.Calls.ShouldNotContain(call => call.StartsWith("gh attestation", StringComparison.Ordinal));
        Layout.CurrentVersion().ShouldBe("9.0.0");
    }

    [Fact]
    public async Task UpgradeRollsBackWhenTheNewVersionDoesNotStart()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        _ = _sandbox.Releases.Publish("9.0.0");
        _sandbox.ServiceStarts = false;

        (await RunAsync(["upgrade"], null, InstalledLayout())).ShouldBe(1);

        Layout.CurrentVersion().ShouldBe(ProductVersion.Current);
        _sandbox.Error.ToString().ShouldContain("voltando para");
    }

    [Fact]
    public async Task RollbackActivatesThePreviousVersion()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        _ = _sandbox.Releases.Publish("9.0.0");
        _ = await RunAsync(["upgrade"], null, InstalledLayout());

        (await RunAsync(["rollback"], null, InstalledLayout())).ShouldBe(0, _sandbox.Error.ToString());

        Layout.CurrentVersion().ShouldBe(ProductVersion.Current);
    }

    [Fact]
    public async Task UpgradeAndRollbackRefuseVersionsWithoutTheInstaller()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());
        _ = _sandbox.Releases.Publish("9.0.0");
        _ = await RunAsync(["upgrade"], null, InstalledLayout());
        _ = _sandbox.Releases.Publish("8.0.0", latest: false);
        _sandbox.MinimumManagedVersion = "9.0.0";

        (await RunAsync(["upgrade", "8.0.0"], null, InstalledLayout())).ShouldBe(1);
        (await RunAsync(["rollback"], null, InstalledLayout())).ShouldBe(1);

        _sandbox.Error.ToString().ShouldContain("anterior ao instalador");
        Layout.CurrentVersion().ShouldBe("9.0.0");
    }

    [Theory]
    [InlineData("0.2.0", false)]
    [InlineData("0.2.0-rc.1", false)]
    [InlineData("0.3.0-rc.1", true)]
    [InlineData("0.3.0", true)]
    [InlineData("0.3.1", true)]
    public void DefaultMinimumAcceptsTheFirstCandidateWithTheInstaller(string version, bool managed)
    {
        var minimum = new SetupContext(Layout, new SetupAnswers(new Dictionary<string, string>(), _sandbox.Output), _sandbox.Runner, _sandbox.Releases, TimeProvider.System, _sandbox.Error).MinimumManagedVersion;

        UpgradeCommand.IsManaged(version, minimum).ShouldBe(managed);
    }

    [Fact]
    public async Task UninstallKeepsConfigurationUnlessPurged()
    {
        var answers = _sandbox.ServiceAnswers();
        answers["POCKETRELAY_AGENT_TERMINAL"] = "true";
        _ = await RunAsync(["setup"], answers);
        var yes = new Dictionary<string, string> { ["POCKETRELAY_UNINSTALL"] = "true" };

        (await RunAsync(["uninstall"], yes, InstalledLayout())).ShouldBe(0, _sandbox.Error.ToString());

        Directory.Exists(Layout.LibraryDirectory).ShouldBeFalse();
        File.Exists(Layout.UnitFile).ShouldBeFalse();
        File.Exists(Path.Combine(Layout.BinDirectory, InstallLayout.CommandLink)).ShouldBeFalse();
        (await File.ReadAllTextAsync(Layout.ClaudeSettings)).ShouldNotContain("pocket-relay-hook");
        File.Exists(Layout.RelayEnv).ShouldBeTrue();
        _sandbox.Runner.Calls.ShouldContain("systemctl --user disable --now pocket-relay.service");

        yes["POCKETRELAY_PURGE"] = "true";
        (await RunAsync(["uninstall", "--purge"], yes, InstalledLayout())).ShouldBe(0);
        Directory.Exists(Layout.ConfigDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task UninstallWithoutConfirmationRemovesNothing()
    {
        _ = await RunAsync(["setup"], _sandbox.ServiceAnswers());

        (await RunAsync(["uninstall"], null, InstalledLayout())).ShouldBe(0);

        Directory.Exists(Layout.LibraryDirectory).ShouldBeTrue();
        _sandbox.Output.ToString().ShouldContain("Nada foi removido");
    }

    /// <summary>O executável rodando de dentro da versão instalada (depois do setup).</summary>
    private InstallLayout InstalledLayout() => Layout with { PackageDirectory = Layout.VersionDirectory(ProductVersion.Current) };

    private Task<int> RunAsync(string[] args, IReadOnlyDictionary<string, string>? answers, InstallLayout? layout = null) =>
        SetupCommands.RunAsync(args, _sandbox.Context(answers, layout), CancellationToken.None);
}
