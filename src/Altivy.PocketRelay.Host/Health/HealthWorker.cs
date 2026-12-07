using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Host.Setup;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Host.Health;

/// <summary>
/// Saúde do Relay (S7-01). Depois que todos os serviços iniciaram, a cada <c>Health:Interval</c>:
/// confere o banco, grava <c>health.json</c> (lido por <c>--health</c>, pelo healthcheck do container e
/// pelo <c>doctor</c>) e avisa o systemd (<c>READY=1</c>, <c>STATUS=</c> e <c>WATCHDOG=1</c>). O watchdog só
/// é renovado enquanto nada está <see cref="HealthState.Unhealthy"/>: um Relay travado ou sem banco é
/// reiniciado pelo systemd, mas falhas de fora (Teams, VS Code) apenas aparecem como degradadas.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed partial class HealthWorker(
    HealthRegistry registry,
    IChannelStateStore store,
    ISystemdNotifier notifier,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    IOptions<RelayOptions> options,
    ILogger<HealthWorker> logger) : BackgroundService
{
    internal const string DatabaseComponent = "database";
    private static readonly TimeSpan s_databaseTimeout = TimeSpan.FromSeconds(5);

    private readonly HealthOptions _options = options.Value.Health;
    private readonly ILogger<HealthWorker> _logger = logger;
    private HealthState? _lastState;

    /// <summary>Intervalo efetivo: o configurado, ou menos para renovar o watchdog ao menos três vezes por prazo.</summary>
    internal TimeSpan Interval =>
        notifier.WatchdogInterval is { } watchdog && watchdog / 3 < _options.Interval ? watchdog / 3 : _options.Interval;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await WaitForStartAsync(stoppingToken))
            return;

        using var timer = new PeriodicTimer(Interval, timeProvider);
        var ready = false;
        do
        {
            var state = await CheckAsync(stoppingToken);
            if (!ready)
            {
                notifier.Notify("READY=1");
                ready = true;
            }

            if (state != HealthState.Unhealthy)
                notifier.Notify("WATCHDOG=1");
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        notifier.Notify("STOPPING=1");
        await base.StopAsync(cancellationToken);
        TryWrite(Report(stopped: true));
    }

    /// <summary>Confere o banco, grava o estado e o informa ao systemd; devolve o pior estado.</summary>
    internal async Task<HealthState> CheckAsync(CancellationToken cancellationToken)
    {
        await CheckDatabaseAsync(cancellationToken);
        var report = Report(stopped: false);
        TryWrite(report);
        var state = report.State;
        var summary = Summary(report);
        notifier.Notify($"STATUS={summary}");
        if (state != _lastState)
        {
            var name = HealthFile.Name(state);
            LogState(name, summary);
            _lastState = state;
        }

        return state;
    }

    internal static string Summary(HealthReport report)
    {
        var problems = report.Components.Where(entry => entry.State != HealthState.Healthy).Select(entry => $"{entry.Name}: {entry.Detail}").ToList();
        return problems.Count == 0 ? $"Relay {report.Version}: tudo funcionando" : $"Relay {report.Version}: {string.Join("; ", problems)}";
    }

    private async Task CheckDatabaseAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(s_databaseTimeout);
        try
        {
            _ = await store.GetStateAsync("relay", "away", timeout.Token);
            registry.Report(DatabaseComponent, HealthState.Healthy, "banco SQLite acessível");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            registry.Report(DatabaseComponent, HealthState.Unhealthy, $"o banco SQLite não respondeu em {s_databaseTimeout.TotalSeconds:0} s");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            registry.Report(DatabaseComponent, HealthState.Unhealthy, $"banco SQLite inacessível ({exception.GetType().Name})");
        }
    }

    private HealthReport Report(bool stopped) =>
        new(ProductVersion.Current, Environment.ProcessId, timeProvider.GetUtcNow(), Interval, stopped, registry.Snapshot());

    private void TryWrite(HealthReport report)
    {
        try
        {
            HealthFile.Write(_options.ResolveFile(), report);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogWriteFailed(exception.GetType().Name);
        }
    }

    private async Task<bool> WaitForStartAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        try
        {
            await started.Task.WaitAsync(stoppingToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(EventId = 1101, Level = LogLevel.Information, Message = "Saúde do Relay: {State} ({Summary}).")]
    private partial void LogState(string state, string summary);

    [LoggerMessage(EventId = 1102, Level = LogLevel.Warning, Message = "Não foi possível gravar o estado de saúde ({Reason}).")]
    private partial void LogWriteFailed(string reason);
}
