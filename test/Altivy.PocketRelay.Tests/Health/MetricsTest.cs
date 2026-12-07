using System.Reflection;
using System.Text.RegularExpressions;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Host.Health;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Health;

/// <summary>Métricas e logs sem conteúdo (S7-02): contadores, <c>--metrics</c>, rotação e modelos de log.</summary>
[Trait("Category", "Unit")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed partial class MetricsTest : IDisposable
{
    /// <summary>
    /// Campos permitidos nos logs: nomes, estados, códigos, tamanhos e ids curtos não reversíveis.
    /// Um campo novo entra aqui só depois de conferir que nunca leva texto de conversa, comando,
    /// caminho de projeto, URL, token ou identidade completa. Exceção conhecida: <c>Line</c> é o
    /// stderr do agente, registrado só em <c>Debug</c> (desligado por padrão; docs/operacao.md).
    /// </summary>
    private static readonly HashSet<string> s_allowedLogFields = new(StringComparer.Ordinal)
    {
        "Agent", "Agents", "Available", "Channel", "Channels", "Count", "Delivery", "DryRun", "EventType", "ExceptionType",
        "ExitCode", "Fingerprint", "HttpStatus", "Identity", "Keep", "Kind", "Length", "Line", "MaxCardBytes", "Outcome", "Reason", "Result",
        "Resumed", "SessionId", "SocketPath", "Source", "State", "Status", "Summary",
    };

    private static readonly DateTimeOffset s_now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pocketrelay-metrics-");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void CountersAddUpByLabelsAndCleanTheValues()
    {
        var metrics = new RelayMetrics();
        metrics.Turn("claude");
        metrics.Turn("claude");
        metrics.Turn("copilot");
        metrics.Request("permission", "vscode", "accepted");
        metrics.Message("teams", "texto com espaço\"e aspas");

        metrics.Snapshot().Select(sample => (sample.Name, string.Join(',', sample.Labels.Select(label => $"{label.Key}={label.Value}")), sample.Value)).ShouldBe(
        [
            (RelayMetrics.Messages, "channel=teams,result=texto_com_espa_o_e_aspas", 1),
            (RelayMetrics.Requests, "kind=permission,outcome=accepted,source=vscode", 1),
            (RelayMetrics.Turns, "agent=claude", 2),
            (RelayMetrics.Turns, "agent=copilot", 1),
        ]);
    }

    [Fact]
    public void ComponentFailureCountsOnlyWhenItStopsBeingHealthy()
    {
        var metrics = new RelayMetrics();
        var registry = new HealthRegistry(TimeProvider.System, metrics);

        registry.Report("agent-host:30f92eb2", HealthState.Healthy, "conectado");
        registry.Report("agent-host:30f92eb2", HealthState.Degraded, "desconectado");
        registry.Report("agent-host:30f92eb2", HealthState.Degraded, "desconectado");
        registry.Report("agent-host:30f92eb2", HealthState.Healthy, "conectado");
        registry.Report("agent-host:aaaabbbb", HealthState.Degraded, "desconectado");

        metrics.Snapshot().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            sample => sample.Labels.ShouldBe([KeyValuePair.Create("component", "agent-host")]),
            sample => sample.Value.ShouldBe(2));
    }

    [Fact]
    public void MetricsCommandRendersPrometheusTextFromTheHealthFile()
    {
        var metrics = new RelayMetrics();
        metrics.Turn("claude");
        metrics.Delivery("teams", "unavailable");
        var report = new HealthReport("0.7.0", 4242, s_now, TimeSpan.FromSeconds(15), Stopped: false,
            [new HealthEntry("teams", HealthState.Degraded, "Workflow fora", s_now)], s_now.AddHours(-1), metrics.Snapshot());
        var path = Path.Combine(_folder.FullName, "health.json");
        HealthFile.Write(path, report);

        var (text, up) = MetricsCommand.Render(HealthFile.Read(path), s_now.AddSeconds(10), _ => true);

        up.ShouldBeTrue();
        text.ShouldContain("pocketrelay_up 1\n");
        text.ShouldContain("pocketrelay_info{version=\"0.7.0\"} 1\n");
        text.ShouldContain($"pocketrelay_start_time_seconds {s_now.AddHours(-1).ToUnixTimeSeconds()}\n");
        text.ShouldContain("pocketrelay_health_state 1\n");
        text.ShouldContain("pocketrelay_component_state{component=\"teams\"} 1\n");
        text.ShouldContain("# TYPE pocketrelay_turns_total counter\npocketrelay_turns_total{agent=\"claude\"} 1\n");
        text.ShouldContain("pocketrelay_channel_deliveries_total{channel=\"teams\",result=\"unavailable\"} 1\n");
        text.ShouldNotContain("Workflow fora");
    }

    [Fact]
    public void MetricsCommandReportsDownWhenTheRelayIsNotRunning()
    {
        var stale = new HealthReport("0.7.0", 4242, s_now, TimeSpan.FromSeconds(15), Stopped: false, []);

        MetricsCommand.Render(null, s_now, _ => true).ShouldBe(("# HELP pocketrelay_up 1 quando o Relay esta rodando e o estado de saude e recente.\n# TYPE pocketrelay_up gauge\npocketrelay_up 0\n", false));
        MetricsCommand.Render(stale, s_now.AddMinutes(5), _ => true).Up.ShouldBeFalse();
        MetricsCommand.Render(stale, s_now, _ => false).Up.ShouldBeFalse();
        MetricsCommand.Render(stale with { Stopped = true }, s_now, _ => true).Up.ShouldBeFalse();
    }

    [Fact]
    public void LogRotatesByCopyTruncateAndKeepsPrivateCopies()
    {
        var log = Path.Combine(_folder.FullName, "relay.log");
        var options = new LogOptions { MaxBytes = 1024, Keep = 2 };
        File.WriteAllText(log, "pequeno\n");
        File.SetUnixFileMode(log, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        LogFileRotator.Check(log, options).ShouldBeFalse();
        File.GetUnixFileMode(log).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        // O systemd escreve com O_APPEND: cada escrita vai para o fim atual, também depois de zerado.
        for (var round = 1; round <= 3; round++)
        {
            File.AppendAllText(log, new string('x', 1100));
            LogFileRotator.Check(log, options).ShouldBeTrue();
            File.AppendAllText(log, "depois\n");
        }

        File.ReadAllText(log).ShouldBe("depois\n");
        File.Exists(LogFileRotator.Copy(log, 1)).ShouldBeTrue();
        File.Exists(LogFileRotator.Copy(log, 2)).ShouldBeTrue();
        File.Exists(LogFileRotator.Copy(log, 3)).ShouldBeFalse();
        File.GetUnixFileMode(LogFileRotator.Copy(log, 1)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        LogFileRotator.Check(null, options).ShouldBeFalse();
    }

    [Fact]
    public void LogFileIsTheConfiguredOneOrTheStandardOutputFile()
    {
        var log = Path.Combine(_folder.FullName, "relay.log");
        var stdout = Path.Combine(_folder.FullName, "fd1");
        File.WriteAllText(log, string.Empty);
        _ = File.CreateSymbolicLink(stdout, log);

        LogFileRotator.Resolve(new LogOptions { File = "/var/log/x.log" }, stdout).ShouldBe("/var/log/x.log");
        LogFileRotator.Resolve(new LogOptions(), stdout).ShouldBe(log);
        LogFileRotator.Resolve(new LogOptions { Rotate = false }, stdout).ShouldBeNull();
        LogFileRotator.Resolve(new LogOptions(), "/dev/null").ShouldBeNull();
        LogFileRotator.Resolve(new LogOptions(), Path.Combine(_folder.FullName, "nao-existe")).ShouldBeNull();
    }

    [Fact]
    public void LogMessagesOnlyCarryAllowedFieldsAndUniqueIds()
    {
        var messages = typeof(HealthWorker).Assembly.GetReferencedAssemblies()
            .Where(name => name.Name?.StartsWith("Altivy.PocketRelay", StringComparison.Ordinal) == true)
            .Select(Assembly.Load)
            .Append(typeof(HealthWorker).Assembly)
            .SelectMany(assembly => assembly.GetTypes())
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .Select(method => (Method: $"{method.DeclaringType?.Name}.{method.Name}", Attribute: method.GetCustomAttribute<LoggerMessageAttribute>()))
            .Where(item => item.Attribute is not null)
            .ToList();

        messages.Count.ShouldBeGreaterThan(50);
        var fields = messages.SelectMany(item => Field().Matches(item.Attribute!.Message ?? string.Empty).Select(match => (item.Method, Field: match.Groups[1].Value)));
        fields.Where(item => !s_allowedLogFields.Contains(item.Field)).ShouldBeEmpty();
        messages.GroupBy(item => item.Attribute!.EventId).Where(group => group.Count() > 1).Select(group => group.Key).ShouldBeEmpty();
    }

    [GeneratedRegex(@"(?<!\{)\{([A-Za-z]+)\}")]
    private static partial Regex Field();
}
