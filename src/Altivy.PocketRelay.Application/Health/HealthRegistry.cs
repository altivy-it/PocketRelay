using System.Collections.Concurrent;

namespace Altivy.PocketRelay.Application.Health;

/// <summary>Estado de um componente do Relay (S7-01).</summary>
internal enum HealthState
{
    /// <summary>Funcionando.</summary>
    Healthy = 0,

    /// <summary>
    /// Falha de algo fora do Relay (Workflow do Teams, VS Code fechado, socket indisponível). O Relay
    /// segue tentando sozinho: reiniciá-lo não resolve, então o serviço não é reiniciado por isso.
    /// </summary>
    Degraded = 1,

    /// <summary>O próprio Relay não funciona (banco inacessível, laço parado): reiniciar ajuda.</summary>
    Unhealthy = 2,
}

/// <summary>Último estado informado por um componente.</summary>
/// <param name="Name">Nome estável (ex.: <c>teams</c>, <c>agent-host:30f92eb2</c>).</param>
/// <param name="State">Estado.</param>
/// <param name="Detail">Texto curto, sem conteúdo de mensagens nem secrets.</param>
/// <param name="At">Quando o estado foi informado.</param>
internal sealed record HealthEntry(string Name, HealthState State, string Detail, DateTimeOffset At);

/// <summary>Onde os conectores informam o próprio estado; lido pelo worker de saúde.</summary>
internal interface IHealthReporter
{
    void Report(string component, HealthState state, string detail);

    void Remove(string component);
}

/// <summary>
/// Estados informados pelos componentes, em memória. Cada passagem de saudável para degradado ou
/// com problema conta em <see cref="RelayMetrics.ComponentFailures"/>, pelo tipo do componente
/// (a parte antes de <c>:</c>, sem o id da sessão).
/// </summary>
internal sealed class HealthRegistry(TimeProvider timeProvider, RelayMetrics? metrics = null) : IHealthReporter
{
    private readonly ConcurrentDictionary<string, HealthEntry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public void Report(string component, HealthState state, string detail)
    {
        bool failed;
        lock (_gate)
        {
            failed = state != HealthState.Healthy && (!_entries.TryGetValue(component, out var previous) || previous.State == HealthState.Healthy);
            _entries[component] = new HealthEntry(component, state, detail, timeProvider.GetUtcNow());
        }

        if (failed)
            metrics?.ComponentFailed(component);
    }

    public void Remove(string component) => _ = _entries.TryRemove(component, out _);

    /// <summary>Estados atuais, em ordem de nome.</summary>
    public IReadOnlyList<HealthEntry> Snapshot() => [.. _entries.Values.OrderBy(entry => entry.Name, StringComparer.Ordinal)];

    /// <summary>O pior estado entre os componentes (saudável quando não há nenhum).</summary>
    public static HealthState Overall(IEnumerable<HealthEntry> entries) =>
        entries.Select(entry => entry.State).DefaultIfEmpty(HealthState.Healthy).Max();
}
