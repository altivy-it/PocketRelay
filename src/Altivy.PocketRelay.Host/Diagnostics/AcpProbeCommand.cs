using Altivy.PocketRelay.Agents.Acp;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;

namespace Altivy.PocketRelay.Host.Diagnostics;

/// <summary>
/// Modo <c>--probe-acp &lt;pasta&gt; [--approve] [--command "copilot --acp"]</c>: confere o conector
/// <c>acp</c> com o agente real, sem Teams, no mesmo roteiro do <c>--probe-claude</c> (pede um arquivo,
/// recusa por padrão ou aprova com <c>--approve</c>).
/// </summary>
internal static class AcpProbeCommand
{
    public const string Switch = "--probe-acp";
    public const string CommandSwitch = "--command";
    private static readonly TimeSpan s_turnTimeout = TimeSpan.FromMinutes(3);

    public static bool IsRequested(string[] args) => args.Contains(Switch, StringComparer.Ordinal);

    /// <returns><c>0</c> quando houve pedido de permissão e fim de turno, <c>1</c> em falha, <c>2</c> em uso incorreto.</returns>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var index = Array.IndexOf(args, Switch);
        if (index + 1 >= args.Length || !Directory.Exists(args[index + 1]))
        {
            await error.WriteLineAsync($"Uso: {Switch} <pasta-existente> [{ClaudeProbeCommand.ApproveSwitch}] [{CommandSwitch} \"{AcpOptions.DefaultCommand}\"]");
            return 2;
        }

        var commandIndex = Array.IndexOf(args, CommandSwitch);
        var command = commandIndex >= 0 && commandIndex + 1 < args.Length ? args[commandIndex + 1] : AcpOptions.DefaultCommand;
        var skip = new HashSet<int> { index, index + 1 };
        if (commandIndex >= 0)
            skip.UnionWith([commandIndex, commandIndex + 1]);

        var rest = args.Where((arg, position) => !skip.Contains(position) && arg != ClaudeProbeCommand.ApproveSwitch).ToArray();
        var builder = PocketRelayServiceRegistration.CreateBuilder(rest);
        var acp = builder.Configuration.GetSection($"{RelayOptions.SectionName}:Acp").Get<AcpOptions>() ?? new AcpOptions();
        using var host = builder.Build();
        var bus = new ConversationBus();
        var loggers = host.Services.GetRequiredService<ILoggerFactory>();
        var runtime = new AcpRuntime(new AgentProcessFactory(loggers), bus, TimeProvider.System, acp, s_turnTimeout, loggers);
        await using var connector = new AcpConnector("probe", new SourceOptions { Command = command }.CommandLine(), runtime);
        return await ClaudeProbeCommand.RunSessionAsync(
            connector, connector, bus, Path.GetFullPath(args[index + 1]), args.Contains(ClaudeProbeCommand.ApproveSwitch, StringComparer.Ordinal), output, error, cancellationToken);
    }
}
