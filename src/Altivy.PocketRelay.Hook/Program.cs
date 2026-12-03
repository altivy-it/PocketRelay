using Altivy.PocketRelay.Hook;

var socket = Environment.GetEnvironmentVariable(HookClient.SocketVariable) is { Length: > 0 } custom ? custom : HookClient.DefaultSocketPath();

// "channel": servidor MCP de channel do Claude Code (docs/agentes/claude-code.md), vivo enquanto a sessão durar.
if (args is ["channel", ..])
{
    using var server = new ChannelServer(
        new StreamReader(Console.OpenStandardInput()),
        new StreamWriter(Console.OpenStandardOutput()),
        socket,
        ChannelLaunch.Detect(),
        TimeSpan.FromSeconds(5));
    return await server.RunAsync(CancellationToken.None);
}

// Hooks do Claude Code: nunca falha a sessao. Sem Relay, sai em silencio e o terminal segue normal.
return await HookClient.RunAsync(Console.OpenStandardInput(), Console.Out, socket, CancellationToken.None);
