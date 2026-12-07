using System.Globalization;
using System.Text;
using Altivy.PocketRelay.Application.Health;

namespace Altivy.PocketRelay.Host.Health;

/// <summary>
/// Modo <c>--metrics</c> (S7-02): imprime, no formato de texto do Prometheus, a saúde e os contadores
/// que o Relay em execução grava no <c>health.json</c>. O Relay não abre portas: para o
/// node_exporter, grave a saída no diretório do textfile collector (docs/operacao.md).
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class MetricsCommand
{
    public const string Switch = "--metrics";

    public static bool IsRequested(string[] args) => args.Contains(Switch, StringComparer.Ordinal);

    /// <returns><c>0</c> com o Relay em execução; <c>1</c> sem estado, parado ou sem resposta.</returns>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TimeProvider timeProvider)
    {
        var report = HealthFile.Read(HealthCommand.ResolveFile(args));
        var (text, up) = Render(report, timeProvider.GetUtcNow(), processId => Directory.Exists($"/proc/{processId}"));
        await output.WriteAsync(text);
        return up ? 0 : 1;
    }

    internal static (string Text, bool Up) Render(HealthReport? report, DateTimeOffset now, Func<int, bool> isRunning)
    {
        var up = report is { Stopped: false } && report.IsFresh(now) && (report.ProcessId <= 0 || isRunning(report.ProcessId));
        var text = new StringBuilder();
        Gauge(text, "pocketrelay_up", "1 quando o Relay esta rodando e o estado de saude e recente.", [(string.Empty, up ? 1 : 0)]);
        if (!up || report is null)
            return (text.ToString(), false);

        Gauge(text, "pocketrelay_info", "Versao do Relay em execucao.", [(Labels([KeyValuePair.Create("version", report.Version)]), 1)]);
        if (report.StartedAt is { } startedAt)
            Gauge(text, "pocketrelay_start_time_seconds", "Inicio do Relay (Unix); os contadores valem desde entao.", [(string.Empty, startedAt.ToUnixTimeSeconds())]);

        Gauge(text, "pocketrelay_health_state", "Pior estado: 0 saudavel, 1 degradado (falha externa), 2 com problema.", [(string.Empty, (long)report.State)]);
        Gauge(text, "pocketrelay_component_state", "Estado de cada componente: 0 saudavel, 1 degradado, 2 com problema.",
            [.. report.Components.Select(entry => (Labels([KeyValuePair.Create("component", entry.Name)]), (long)entry.State))]);

        foreach (var group in (report.Metrics ?? []).GroupBy(sample => sample.Name, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var name = $"{group.Key}_total";
            var help = RelayMetrics.Descriptions.TryGetValue(group.Key, out var description) ? description : group.Key;
            _ = text.Append(CultureInfo.InvariantCulture, $"# HELP {name} {help}\n# TYPE {name} counter\n");
            foreach (var sample in group)
                _ = text.Append(CultureInfo.InvariantCulture, $"{name}{Labels(sample.Labels)} {sample.Value}\n");
        }

        return (text.ToString(), true);
    }

    private static void Gauge(StringBuilder text, string name, string help, IReadOnlyList<(string Labels, long Value)> samples)
    {
        if (samples.Count == 0)
            return;

        _ = text.Append(CultureInfo.InvariantCulture, $"# HELP {name} {help}\n# TYPE {name} gauge\n");
        foreach (var (labels, value) in samples)
            _ = text.Append(CultureInfo.InvariantCulture, $"{name}{labels} {value}\n");
    }

    private static string Labels(IReadOnlyList<KeyValuePair<string, string>> labels) =>
        labels.Count == 0 ? string.Empty : $"{{{string.Join(',', labels.Select(label => $"{label.Key}=\"{Escape(label.Value)}\""))}}}";

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
}
