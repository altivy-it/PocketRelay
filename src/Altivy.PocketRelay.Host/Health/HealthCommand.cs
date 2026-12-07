using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Host.Setup;

namespace Altivy.PocketRelay.Host.Health;

/// <summary>
/// Modo <c>--health</c>: lê o <c>health.json</c> gravado pelo Relay em execução e diz se ele está vivo.
/// Não carrega a configuração inteira nem contata nada, para servir de healthcheck do container
/// (<c>HealthCmd</c> do Quadlet, <c>healthcheck</c> do compose) a cada poucos segundos.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class HealthCommand
{
    public const string Switch = "--health";

    public static bool IsRequested(string[] args) => args.Contains(Switch, StringComparer.Ordinal);

    /// <returns>
    /// <c>0</c> com o Relay saudável ou degradado (falha de fora, que ele contorna sozinho);
    /// <c>1</c> sem estado, parado, com estado antigo ou com problema do próprio Relay.
    /// </returns>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TimeProvider timeProvider)
    {
        var path = ResolveFile(args);
        var (code, lines) = Evaluate(HealthFile.Read(path), path, timeProvider.GetUtcNow(), IsRunning);
        foreach (var line in lines)
            await output.WriteLineAsync(line);

        return code;
    }

    /// <summary>Arquivo de estado: <c>Health:File</c> do <c>--env-file</c> ou do ambiente, ou o padrão.</summary>
    internal static string ResolveFile(string[] args)
    {
        var envFile = SetupCommands.Option(args, PocketRelayServiceRegistration.EnvFileSwitch);
        var configured = Environment.GetEnvironmentVariable(HealthOptions.FileVariable) is { Length: > 0 } fromEnvironment
            ? fromEnvironment
            : envFile is not null && File.Exists(envFile) ? EnvFile.Load(envFile).Get(HealthOptions.FileVariable) : null;
        return configured is { Length: > 0 } ? configured : HealthOptions.DefaultFile();
    }

    internal static (int Code, IReadOnlyList<string> Lines) Evaluate(HealthReport? report, string path, DateTimeOffset now, Func<int, bool> isRunning)
    {
        if (report is null)
            return (1, [$"Sem estado de saúde em {path}: o Relay não está rodando (ou é anterior à 0.7.0)."]);

        var age = now - report.At;
        if (report.Stopped)
            return (1, [$"Relay {report.Version} parado (encerrado há {Age(age)})."]);

        if (!report.IsFresh(now) || (report.ProcessId > 0 && !isRunning(report.ProcessId)))
            return (1, [$"Relay {report.Version} sem resposta: o estado é de há {Age(age)} (processo {report.ProcessId} {(isRunning(report.ProcessId) ? "travado" : "encerrado")})."]);

        var state = report.State;
        var title = state switch
        {
            HealthState.Healthy => "saudável",
            HealthState.Degraded => "funcionando, com falha externa (o Relay tenta de novo sozinho)",
            _ => "com problema",
        };

        List<string> lines = [$"Relay {report.Version} {title} (estado de há {Age(age)})."];
        lines.AddRange(report.Components.Select(entry => $"  {Mark(entry.State)} {entry.Name}: {entry.Detail}"));
        return (state == HealthState.Unhealthy ? 1 : 0, lines);
    }

    private static bool IsRunning(int processId) => Directory.Exists($"/proc/{processId}");

    private static string Mark(HealthState state) => state switch
    {
        HealthState.Healthy => "✓",
        HealthState.Degraded => "!",
        _ => "✗",
    };

    private static string Age(TimeSpan age) =>
        age < TimeSpan.FromMinutes(2) ? $"{Math.Max(0, (int)age.TotalSeconds)} s" : age < TimeSpan.FromHours(2) ? $"{(int)age.TotalMinutes} min" : $"{(int)age.TotalHours} h";
}
