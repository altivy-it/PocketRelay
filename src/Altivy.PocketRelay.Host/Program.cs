using Altivy.PocketRelay.Host;
using Altivy.PocketRelay.Host.Diagnostics;
using Altivy.PocketRelay.Host.Health;
using Altivy.PocketRelay.Host.Setup;
using Altivy.PocketRelay.Agents.AgentHost.Discovery;

if (!OperatingSystem.IsWindows() && SetupCommands.IsRequested(args))
{
    using var setupCancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        setupCancellation.Cancel();
    };
    return await SetupCommands.RunAsync(args, setupCancellation.Token);
}

if (!OperatingSystem.IsWindows() && HealthCommand.IsRequested(args))
    return await HealthCommand.RunAsync(args, Console.Out, TimeProvider.System);

if (!OperatingSystem.IsWindows() && MetricsCommand.IsRequested(args))
    return await MetricsCommand.RunAsync(args, Console.Out, TimeProvider.System);

if (ChatDiscoveryCommand.IsRequested(args))
    return await ChatDiscoveryCommand.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);

if (AhpTurnProbeCommand.IsRequested(args))
    return await AhpTurnProbeCommand.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);

if (NewCardCommand.IsRequested(args))
    return await NewCardCommand.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);

if (PairCommand.IsRequested(args))
    return await PairCommand.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);

if (AcpProbeCommand.IsRequested(args))
    return await AcpProbeCommand.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);

if (ClaudeProbeCommand.IsRequested(args))
    return await ClaudeProbeCommand.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);

if (TeamsProbeCommand.IsRequested(args))
{
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cancellation.Cancel();
    };

    using var probeHost = TeamsProbeCommand.CreateBuilder(args).Build();
    try
    {
        return await TeamsProbeCommand.RunAsync(probeHost.Services, Console.Out, Console.Error, cancellation.Token);
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        await Console.Error.WriteLineAsync("Prova cancelada.");
        return 1;
    }
}

var builder = PocketRelayServiceRegistration.CreateBuilder(args);
await builder.Build().RunAsync();
return 0;
