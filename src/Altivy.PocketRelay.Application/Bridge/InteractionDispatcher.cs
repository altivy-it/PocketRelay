using System.Collections.Concurrent;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Interactions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Application.Bridge;

/// <summary>
/// Le a fila de pedidos de todas as fontes e conduz cada um pelo <see cref="IInteractionBridge"/>,
/// sem processar em paralelo o mesmo pedido da mesma fonte.
/// </summary>
internal sealed partial class InteractionDispatcher(
    IInteractionQueue queue,
    IInteractionBridge bridge,
    IOptions<RelayOptions> options,
    ILogger<InteractionDispatcher> logger) : BackgroundService
{
    private readonly ILogger<InteractionDispatcher> _logger = logger;
    private readonly ConcurrentDictionary<string, Task> _inFlight = new(StringComparer.Ordinal);

    internal int InFlightCount => _inFlight.Count;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var agents = string.Join(", ", options.Value.EffectiveAgents().Where(source => source.Enabled).Select(source => source.Name));
            var channels = string.Join(", ", options.Value.EffectiveChannels().Where(channel => channel.Enabled).Select(channel => channel.Name));
            LogStarting(options.Value.DryRun, agents, channels);
        }

        if (options.Value.UsesLegacySources)
            LogLegacySources();

        await foreach (var interaction in queue.Reader.ReadAllAsync(stoppingToken))
            Dispatch(interaction, stoppingToken);
    }

    internal static string InFlightKey(PendingInteraction interaction) => $"{interaction.Origin.Source}/{interaction.Key}";

    private void Dispatch(PendingInteraction interaction, CancellationToken cancellationToken)
    {
        var key = InFlightKey(interaction);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_inFlight.TryAdd(key, gate.Task))
            return;

        _ = Task.Run(() => ProcessAsync(interaction, key, gate, cancellationToken), CancellationToken.None);
    }

    private async Task ProcessAsync(PendingInteraction interaction, string key, TaskCompletionSource gate, CancellationToken cancellationToken)
    {
        try
        {
            _ = await bridge.ProcessAsync(interaction, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Encerramento do servico; o pedido permanece pendente na fonte.
        }
        finally
        {
            _ = _inFlight.TryRemove(key, out _);
            _ = gate.TrySetResult();
        }
    }

    [LoggerMessage(EventId = 2001, Level = LogLevel.Information, Message = "Relay iniciado (DryRun={DryRun}, agentes: {Agents}, canais: {Channels}).")]
    private partial void LogStarting(bool dryRun, string agents, string channels);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Warning, Message = "Relay:Sources e o nome antigo; renomeie para Relay:Agents (RELAY_Relay__Agents__N__...).")]
    private partial void LogLegacySources();
}
