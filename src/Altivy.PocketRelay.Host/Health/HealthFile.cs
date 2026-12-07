using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Host.Setup;

namespace Altivy.PocketRelay.Host.Health;

/// <summary>Estado gravado em <c>health.json</c>: o pior estado, quando e por quem, e cada componente.</summary>
/// <param name="Version">Versão do Relay.</param>
/// <param name="ProcessId">PID do Relay que gravou.</param>
/// <param name="At">Instante da gravação.</param>
/// <param name="Interval">Intervalo entre gravações; o arquivo vale por três intervalos.</param>
/// <param name="Stopped">O Relay foi encerrado e gravou o estado final.</param>
/// <param name="Components">Estados dos componentes.</param>
/// <param name="StartedAt">Início do Relay; os contadores valem desde então.</param>
/// <param name="Metrics">Contadores de operação (<see cref="RelayMetrics"/>).</param>
internal sealed record HealthReport(
    string Version,
    int ProcessId,
    DateTimeOffset At,
    TimeSpan Interval,
    bool Stopped,
    IReadOnlyList<HealthEntry> Components,
    DateTimeOffset? StartedAt = null,
    IReadOnlyList<MetricSample>? Metrics = null)
{
    /// <summary>O pior estado entre os componentes.</summary>
    public HealthState State => HealthRegistry.Overall(Components);

    /// <summary>O arquivo é recente o bastante para descrever o Relay em execução.</summary>
    public bool IsFresh(DateTimeOffset now) => now - At <= (Interval * 3) + TimeSpan.FromSeconds(5);
}

/// <summary>Leitura e gravação do <c>health.json</c> (<c>0600</c>, troca atômica, sem secrets nem conteúdo).</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class HealthFile
{
    private const int SchemaVersion = 1;

    public static void Write(string path, HealthReport report) => PrivateFiles.Write(path, Serialize(report));

    public static string Serialize(HealthReport report)
    {
        var components = new JsonArray();
        foreach (var entry in report.Components)
        {
            components.Add((JsonNode)new JsonObject
            {
                ["name"] = entry.Name,
                ["state"] = Name(entry.State),
                ["detail"] = entry.Detail,
                ["at"] = entry.At.ToString("O", CultureInfo.InvariantCulture),
            });
        }

        var metrics = new JsonArray();
        foreach (var sample in report.Metrics ?? [])
        {
            var labels = new JsonObject();
            foreach (var label in sample.Labels)
                labels[label.Key] = label.Value;

            metrics.Add((JsonNode)new JsonObject { ["name"] = sample.Name, ["labels"] = labels, ["value"] = sample.Value });
        }

        var root = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["version"] = report.Version,
            ["pid"] = report.ProcessId,
            ["at"] = report.At.ToString("O", CultureInfo.InvariantCulture),
            ["intervalSeconds"] = (int)report.Interval.TotalSeconds,
            ["state"] = report.Stopped ? "stopped" : Name(report.State),
            ["components"] = components,
            ["metrics"] = metrics,
        };
        if (report.StartedAt is { } startedAt)
            root["startedAt"] = startedAt.ToString("O", CultureInfo.InvariantCulture);

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>Lê o arquivo; <see langword="null"/> quando não existe ou não é um estado válido.</summary>
    public static HealthReport? Read(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static HealthReport? Parse(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || Number(root, "schemaVersion") != SchemaVersion)
                return null;

            var components = new List<HealthEntry>();
            if (root["components"] is JsonArray array)
            {
                foreach (var item in array.OfType<JsonObject>())
                {
                    if (Text(item, "name") is { } name && State(Text(item, "state")) is { } state)
                        components.Add(new HealthEntry(name, state, Text(item, "detail") ?? string.Empty, Time(item, "at") ?? default));
                }
            }

            var metrics = new List<MetricSample>();
            if (root["metrics"] is JsonArray samples)
            {
                foreach (var item in samples.OfType<JsonObject>())
                {
                    if (Text(item, "name") is not { } name || Number(item, "value") is not { } value)
                        continue;

                    var labels = item["labels"] is JsonObject labelObject
                        ? labelObject.Select(pair => KeyValuePair.Create(pair.Key, pair.Value is JsonValue text && text.TryGetValue<string>(out var label) ? label : string.Empty)).ToList()
                        : [];
                    metrics.Add(new MetricSample(name, labels, value));
                }
            }

            return Time(root, "at") is { } at
                ? new HealthReport(Text(root, "version") ?? "?", (int)(Number(root, "pid") ?? 0), at, TimeSpan.FromSeconds(Number(root, "intervalSeconds") ?? 15),
                    Text(root, "state") == "stopped", components, Time(root, "startedAt"), metrics)
                : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public static string Name(HealthState state) => state switch
    {
        HealthState.Healthy => "healthy",
        HealthState.Degraded => "degraded",
        _ => "unhealthy",
    };

    private static HealthState? State(string? name) => name switch
    {
        "healthy" => HealthState.Healthy,
        "degraded" => HealthState.Degraded,
        "unhealthy" => HealthState.Unhealthy,
        _ => null,
    };

    private static string? Text(JsonObject json, string property) =>
        json[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static long? Number(JsonObject json, string property) =>
        json[property] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static DateTimeOffset? Time(JsonObject json, string property) =>
        DateTimeOffset.TryParse(Text(json, property), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
}
