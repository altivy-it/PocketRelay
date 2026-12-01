using Altivy.PocketRelay.Hook;

// Hooks do Claude Code: nunca falha a sessao. Sem Relay, sai em silencio e o terminal segue normal.
return await HookClient.RunAsync(
    Console.OpenStandardInput(),
    Console.Out,
    Environment.GetEnvironmentVariable(HookClient.SocketVariable) is { Length: > 0 } socket ? socket : HookClient.DefaultSocketPath(),
    CancellationToken.None);
