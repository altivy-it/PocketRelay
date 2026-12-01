using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Agents.AgentHost;
using Altivy.PocketRelay.Application.Configuration;

namespace Altivy.PocketRelay.Host.Diagnostics;

/// <summary>
/// Modo <c>--probe-ahp-turn &lt;ahp-chat:/id&gt; [texto]</c> (S5-01): verifica se um cliente adicional
/// pode iniciar um turno num chat existente do Agent Host. Assina o chat informado, despacha
/// <c>chat/turnStarted</c> com uma mensagem inofensiva e mostra se o host aceitou, o que o agente
/// respondeu e como o turno terminou. Age somente no chat passado explicitamente.
/// </summary>
internal static class AhpTurnProbeCommand
{
    public const string Switch = "--probe-ahp-turn";
    internal const string DefaultText = "Teste do Pocket Relay: responda apenas com a palavra ok-relay, sem usar ferramentas.";
    private static readonly TimeSpan s_turnTimeout = TimeSpan.FromMinutes(3);

    public static bool IsRequested(string[] args) => args.Contains(Switch, StringComparer.Ordinal);

    /// <returns><c>0</c> com turno aceito e concluído, <c>1</c> recusado ou falho, <c>2</c> uso incorreto.</returns>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var index = Array.IndexOf(args, Switch);
        var chat = index + 1 < args.Length ? args[index + 1] : string.Empty;
        if (!chat.StartsWith(AhpProtocol.ChatScheme, StringComparison.Ordinal) || chat.Length == AhpProtocol.ChatScheme.Length)
        {
            await error.WriteLineAsync($"Uso: {Switch} <ahp-chat:/id> [texto]  (veja --list-chats)");
            return 2;
        }

        var hasText = index + 2 < args.Length && !args[index + 2].StartsWith("--", StringComparison.Ordinal);
        var text = hasText ? args[index + 2] : DefaultText;
        var last = hasText ? index + 2 : index + 1;
        var builder = PocketRelayServiceRegistration.CreateBuilder([.. args.Where((_, position) => position < index || position > last)]);
        var options = builder.Configuration.GetSection($"{RelayOptions.SectionName}:AgentHost").Get<AgentHostOptions>() ?? new AgentHostOptions();
        using var host = builder.Build();

        try
        {
            if (!RelayOptionsValidator.IsLoopbackWebSocket(options.Endpoint))
                throw new InvalidOperationException("AgentHost:Endpoint deve ser ws/wss em loopback.");

            var token = await host.Services.GetRequiredService<ISecretFileReader>().ReadTextAsync(options.TokenFile, cancellationToken);
            await using var connection = host.Services.GetRequiredService<IAhpConnectionFactory>().Create();
            await connection.ConnectAsync(new Uri(options.Endpoint), token, cancellationToken);
            var clientId = Guid.NewGuid().ToString("N");
            _ = await connection.RequestAsync(AhpProtocol.InitializeMethod, AhpActionFactory.Initialize(clientId, "probe"), cancellationToken);
            _ = await connection.RequestAsync(AhpProtocol.SubscribeMethod, AhpActionFactory.Subscribe(chat), cancellationToken);

            var turnId = Guid.NewGuid().ToString();
            var action = TurnStarted(turnId, text, DateTimeOffset.UtcNow);
            await output.WriteLineAsync($"Despachando chat/turnStarted (turno {turnId}) em {chat}: \"{text}\"");
            await connection.NotifyAsync(AhpProtocol.DispatchActionMethod, AhpActionFactory.Dispatch(chat, 1, action), cancellationToken);
            return await FollowAsync(connection, clientId, turnId, output, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or AhpProtocolException or IOException
            or UnauthorizedAccessException or WebSocketException or AhpConnectionClosedException or TimeoutException)
        {
            await error.WriteLineAsync($"Falha na prova do turno AHP ({exception.GetType().Name}): {exception.Message}");
            return 1;
        }
    }

    /// <summary>Ação de início de turno pelo cliente, no formato observado no Agent Host 1.146.0.</summary>
    internal static JsonObject TurnStarted(string turnId, string text, DateTimeOffset startedAt) => new()
    {
        ["type"] = AhpProtocol.TurnStarted,
        ["turnId"] = turnId,
        ["startedAt"] = startedAt.ToString("O", CultureInfo.InvariantCulture),
        ["message"] = new JsonObject { ["text"] = text, ["origin"] = new JsonObject { ["kind"] = "user" } },
    };

    private static async Task<int> FollowAsync(IAhpConnection connection, string clientId, string turnId, TextWriter output, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(s_turnTimeout);
        var accepted = false;
        try
        {
            await foreach (var notification in connection.Notifications.ReadAllAsync(deadline.Token))
            {
                if (notification.Method != AhpProtocol.ActionNotification || notification.Parameters.ValueKind != JsonValueKind.Object)
                    continue;

                var parameters = notification.Parameters;
                if (!accepted && IsOwnEcho(parameters, clientId))
                {
                    if (parameters.TryGetProperty("rejectionReason", out var reason))
                    {
                        await output.WriteLineAsync($"[recusado pelo host] {reason}");
                        return 1;
                    }

                    accepted = true;
                    await output.WriteLineAsync("[aceito pelo host] o turno foi registrado no chat");
                }

                if (!parameters.TryGetProperty("action", out var action) || AhpStateReader.GetString(action, "turnId") is not { } actionTurn || actionTurn != turnId)
                    continue;

                var type = AhpStateReader.GetString(action, "type") ?? "?";
                await output.WriteLineAsync($"[{type}] {Summary(action)}");
                if (type is AhpProtocol.TurnComplete)
                    return accepted ? 0 : 1;

                if (type is AhpProtocol.TurnCancelled)
                    return 1;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await output.WriteLineAsync($"[sem conclusão em {s_turnTimeout.TotalMinutes:0} min] aceito={accepted}");
        }

        return 1;
    }

    private static bool IsOwnEcho(JsonElement parameters, string clientId) =>
        parameters.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.Object
        && origin.TryGetProperty("clientId", out var id) && id.GetString() == clientId;

    /// <summary>Texto útil da ação (trecho de resposta, nome de ferramenta, motivo), sem o JSON inteiro.</summary>
    private static string Summary(JsonElement action)
    {
        foreach (var name in new[] { "content", "text", "delta", "reason", "toolName", "displayName" })
        {
            if (action.TryGetProperty(name, out var value))
                return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText();
        }

        if (action.TryGetProperty("part", out var part))
            return part.GetRawText();

        return string.Empty;
    }
}
