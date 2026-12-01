using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altivy.PocketRelay.Hook;

/// <summary>
/// Cliente dos hooks do Claude Code (<c>PermissionRequest</c>, <c>Notification</c>, <c>Stop</c>):
/// lê o JSON do stdin, entrega ao Pocket Relay pelo socket Unix e, para <c>PermissionRequest</c>,
/// devolve a decisão no formato do Claude Code. Qualquer falha (Relay parado, socket ausente,
/// resposta inválida) termina com código 0 e sem saída: a sessão segue como se não houvesse hook.
/// </summary>
internal static class HookClient
{
    public const string SocketVariable = "POCKETRELAY_HOOK_SOCKET";
    private const int MaxInputBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan s_connectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_noticeTimeout = TimeSpan.FromSeconds(5);

    public static async Task<int> RunAsync(Stream input, TextWriter output, string socketPath, CancellationToken cancellationToken)
    {
        try
        {
            var payload = await ReadPayloadAsync(input, cancellationToken);
            if (payload?["hook_event_name"] is not JsonValue eventValue || !eventValue.TryGetValue<string>(out var hookEvent))
                return 0;

            var waitsDecision = hookEvent == "PermissionRequest";
            var request = new JsonObject { ["event"] = hookEvent, ["payload"] = payload };
            var reply = await ExchangeAsync(socketPath, request.ToJsonString(), waitsDecision, cancellationToken);
            if (waitsDecision && Decision(reply) is { } decision)
                await output.WriteLineAsync(decision);
        }
        catch (Exception exception) when (exception is IOException or SocketException or JsonException
            or OperationCanceledException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Sem Relay: sem decisão.
        }

        return 0;
    }

    /// <summary><c>$XDG_RUNTIME_DIR/pocketrelay/hooks.sock</c> ou, sem ele, <c>~/.local/state/pocketrelay/hooks.sock</c> (o mesmo do Relay).</summary>
    public static string DefaultSocketPath()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var root = !string.IsNullOrWhiteSpace(runtime) && Path.IsPathRooted(runtime)
            ? runtime
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        return Path.Combine(root, "pocketrelay", "hooks.sock");
    }

    /// <summary>Saída do hook para o Claude Code, ou <see langword="null"/> quando o Relay não decidiu.</summary>
    internal static string? Decision(string? reply)
    {
        if (reply is null || JsonNode.Parse(reply) is not JsonObject root
            || root["decision"] is not JsonValue value || !value.TryGetValue<string>(out var decision))
            return null;

        var verdict = new JsonObject();
        switch (decision)
        {
            case "allow":
                verdict["behavior"] = "allow";
                break;
            case "deny":
                verdict["behavior"] = "deny";
                verdict["message"] = root["message"] is JsonValue message && message.TryGetValue<string>(out var text)
                    ? text
                    : "Recusado no Pocket Relay.";
                break;
            default:
                return null;
        }

        return new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject { ["hookEventName"] = "PermissionRequest", ["decision"] = verdict },
        }.ToJsonString();
    }

    private static async Task<JsonObject?> ReadPayloadAsync(Stream input, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxInputBytes)
                return null;

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        return buffer.Length == 0 ? null : JsonNode.Parse(buffer.ToArray()) as JsonObject;
    }

    /// <summary>
    /// Envia uma linha e lê a resposta. Para pedidos de permissão não há prazo próprio: o Claude
    /// Code encerra o hook pelo <c>timeout</c> configurado, e o Relay responde dentro do seu prazo.
    /// </summary>
    private static async Task<string?> ExchangeAsync(string socketPath, string line, bool waitsDecision, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            connect.CancelAfter(s_connectTimeout);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), connect.Token);
        }

        await using var stream = new NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancellationToken);

        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!waitsDecision)
            reading.CancelAfter(s_noticeTimeout);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadLineAsync(reading.Token);
    }
}
