using Altivy.PocketRelay.Application.Configuration;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Host.Setup;

/// <summary>Dependências dos subcomandos de instalação, trocadas por dublês nos testes.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed record SetupContext(
    InstallLayout Layout,
    ISetupTerminal Terminal,
    IProcessRunner Runner,
    IReleaseSource Releases,
    TimeProvider Time,
    TextWriter Error)
{
    public TextWriter Output => Terminal.Output;

    public ServiceManager Service => new(Layout, Runner, Time);

    public ContainerCompose Container => new(Layout, Runner);

    public QuadletContainer Quadlet => new(Layout, Runner);

    public PackageInstaller Installer => new(Layout, Releases, Runner, Output);

    /// <summary>Prazo para o serviço registrar <c>Relay iniciado</c> depois de iniciar ou reiniciar.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Primeira versão publicada com os subcomandos de instalação (a candidata da 0.3.0). Ativar
    /// uma anterior deixaria o comando <c>pocket-relay</c> apontando para um binário sem
    /// <c>upgrade</c> nem <c>rollback</c>.
    /// </summary>
    public string MinimumManagedVersion { get; init; } = "0.3.0-rc.1";
}

/// <summary>
/// Subcomandos de instalação, no primeiro argumento: <c>setup</c>, <c>doctor</c>, <c>upgrade</c>,
/// <c>rollback</c> e <c>uninstall</c> (docs/instalacao.md).
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class SetupCommands
{
    public const string Setup = "setup";
    public const string Doctor = "doctor";
    public const string Upgrade = "upgrade";
    public const string Rollback = "rollback";
    public const string Uninstall = "uninstall";
    public const string YesSwitch = "--yes";

    public static bool IsRequested(string[] args) =>
        args.Length > 0 && args[0] is Setup or Doctor or Upgrade or Rollback or Uninstall or "help-setup";

    /// <summary>Executa o subcomando com as dependências reais.</summary>
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var answers = Option(args, SetupCommand.AnswersSwitch);
        ISetupTerminal terminal = answers is null
            ? new ConsoleSetupTerminal()
            : File.Exists(answers) ? SetupAnswers.Load(answers, Console.Out) : throw new ArgumentException($"Arquivo de respostas inexistente: {answers}.");
        if (args.Contains(YesSwitch, StringComparer.Ordinal) && answers is null)
        {
            // --yes confirma a ação pedida; o resto fica nos padrões das perguntas.
            terminal = new SetupAnswers(new Dictionary<string, string>
            {
                [$"{SetupAnswers.Prefix}UPGRADE"] = "true",
                [$"{SetupAnswers.Prefix}ROLLBACK"] = "true",
                [$"{SetupAnswers.Prefix}UNINSTALL"] = "true",
                [$"{SetupAnswers.Prefix}PURGE"] = "true",
            }, Console.Out);
        }

        using var releases = new GitHubReleaseSource();
        var context = new SetupContext(InstallLayout.ForCurrentUser(), terminal, new ProcessRunner(), releases, TimeProvider.System, Console.Error);
        return await RunAsync(args, context, cancellationToken);
    }

    public static async Task<int> RunAsync(string[] args, SetupContext context, CancellationToken cancellationToken)
    {
        try
        {
            return args[0] switch
            {
                Setup => await SetupCommand.RunAsync(context, cancellationToken),
                Doctor => await DoctorCommand.RunAsync(context, cancellationToken),
                Upgrade => await UpgradeCommand.RunAsync(Positional(args), context, cancellationToken),
                Rollback => await UpgradeCommand.RollbackAsync(Positional(args), context, cancellationToken),
                Uninstall => await UninstallCommand.RunAsync(args.Contains(UninstallCommand.PurgeSwitch, StringComparer.Ordinal), context, cancellationToken),
                _ => await HelpAsync(context.Output),
            };
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            await context.Error.WriteLineAsync($"Erro: {exception.Message}");
            return 1;
        }
        catch (OperationCanceledException)
        {
            await context.Error.WriteLineAsync("Cancelado.");
            return 1;
        }
    }

    /// <summary>
    /// Valida o <c>relay.env</c> com o mesmo validador da partida do serviço; devolve as falhas.
    /// </summary>
    public static IReadOnlyList<string> Validate(string relayEnv, out RelayOptions? options)
    {
        options = null;
        try
        {
            using var host = PocketRelayServiceRegistration.CreateBuilder([PocketRelayServiceRegistration.EnvFileSwitch, relayEnv]).Build();
            options = host.Services.GetRequiredService<IOptions<RelayOptions>>().Value;
            return [];
        }
        catch (OptionsValidationException exception)
        {
            return [.. exception.Failures];
        }
    }

    /// <summary>UID e GID do usuário, pelo <c>id</c>.</summary>
    public static async Task<(string Uid, string Gid)> UserIdsAsync(IProcessRunner runner, CancellationToken cancellationToken)
    {
        var id = runner.Find("id") ?? throw new InvalidOperationException("Comando id não encontrado.");
        var uid = (await runner.RunAsync(id, ["-u"], cancellationToken)).Output.Trim();
        var gid = (await runner.RunAsync(id, ["-g"], cancellationToken)).Output.Trim();
        return (uid, gid);
    }

    /// <summary>Caminho real (links resolvidos) de uma pasta existente.</summary>
    public static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var parts = full.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "/";
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            var info = new DirectoryInfo(current);
            if (info.LinkTarget is not null)
                current = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current;
        }

        return current;
    }

    internal static string? Option(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string? Positional(string[] args) => args.Skip(1).FirstOrDefault(arg => !arg.StartsWith('-'));

    private static async Task<int> HelpAsync(TextWriter output)
    {
        await output.WriteLineAsync("""
            Uso: pocket-relay <comando>
              setup [--answers <arquivo>]   Assistente: instala esta versão, configura canal e agentes, testa e inicia
              doctor                        Confere instalação, configuração, agente, canal e serviço
              upgrade [<versão>] [--yes]    Baixa, confere e ativa outra versão; volta sozinho se não iniciar
              rollback [<versão>] [--yes]   Volta para uma versão instalada (padrão: a anterior)
              uninstall [--purge] [--yes]   Remove serviço e aplicação; --purge também apaga configuração e dados
            """);
        return 0;
    }
}
