namespace Altivy.PocketRelay.Host.Setup;

/// <summary>
/// Servidor de channel do Pocket Relay (S3-10) no escopo do usuário do Claude Code:
/// <c>claude mcp add -s user pocket-relay -- ~/.local/bin/pocket-relay-hook channel</c>. Ele sobe em toda
/// sessão, mas só age nas abertas com <c>--dangerously-load-development-channels server:pocket-relay</c>.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class ClaudeChannelRegistration
{
    public const string ServerName = "pocket-relay";

    public static async Task RegisterAsync(SetupContext context, CancellationToken cancellationToken)
    {
        var (runner, terminal, output) = (context.Runner, context.Terminal, context.Output);
        if (runner.Find("claude") is not { } claude)
        {
            await output.WriteLineAsync("Channel não registrado (claude não encontrado no PATH): veja docs/agentes/claude-code.md.");
            return;
        }

        if ((await runner.RunAsync(claude, ["mcp", "get", ServerName], cancellationToken)).Succeeded)
        {
            await output.WriteLineAsync($"Servidor de channel {ServerName} já registrado no Claude Code.");
            return;
        }

        if (!terminal.Confirm("CLAUDE_CHANNEL",
                $"Registrar o servidor de channel {ServerName} no Claude Code (claude mcp add -s user)? Ele só age nas sessões abertas com --dangerously-load-development-channels server:{ServerName}.",
                defaultValue: true))
        {
            await output.WriteLineAsync("Channel não registrado: sessões do terminal seguem com /ausente e /exit + /retomar.");
            return;
        }

        var hook = Path.Combine(context.Layout.BinDirectory, InstallLayout.HookExecutable);
        var result = await runner.RunAsync(claude, ["mcp", "add", "-s", "user", ServerName, "--", hook, "channel"], cancellationToken);
        await output.WriteLineAsync(result.Succeeded
            ? $"Channel registrado. Para conversar pelo canal com uma sessão do terminal, abra-a com: claude --dangerously-load-development-channels server:{ServerName}"
            : $"claude mcp add falhou (código {result.ExitCode}); registre depois com: claude mcp add -s user {ServerName} -- {hook} channel");
    }

    public static async Task RemoveAsync(SetupContext context, CancellationToken cancellationToken)
    {
        var (runner, terminal, output) = (context.Runner, context.Terminal, context.Output);
        if (runner.Find("claude") is not { } claude
            || !(await runner.RunAsync(claude, ["mcp", "get", ServerName], cancellationToken)).Succeeded
            || !terminal.Confirm("REMOVE_CLAUDE_CHANNEL", $"Remover o servidor de channel {ServerName} do Claude Code?", defaultValue: true))
            return;

        var result = await runner.RunAsync(claude, ["mcp", "remove", "-s", "user", ServerName], cancellationToken);
        await output.WriteLineAsync(result.Succeeded
            ? "Servidor de channel removido do Claude Code."
            : $"claude mcp remove falhou (código {result.ExitCode}); remova com: claude mcp remove -s user {ServerName}");
    }
}
