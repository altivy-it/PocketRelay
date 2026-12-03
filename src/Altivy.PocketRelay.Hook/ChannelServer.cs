using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altivy.PocketRelay.Hook;

/// <summary>
/// Servidor MCP (stdio, JSON-RPC linha a linha) de channel do Claude Code
/// (<c>pocket-relay-hook channel</c>). Liga uma sessão aberta no terminal ao Pocket Relay pelo socket
/// dos hooks: mensagens do app de mensagens viram <c>notifications/claude/channel</c>, a ferramenta
/// <c>reply</c> devolve a resposta e os pedidos de permissão vão ao canal
/// (<c>claude/channel/permission</c>). Sem Relay, tenta de novo de tempos em tempos; a sessão segue normal.
/// Libera a entrada e a saída recebidas.
/// </summary>
internal sealed class ChannelServer : IDisposable
{
    /// <summary>Versão do MCP negociada (a do Claude Code 2.1.332).</summary>
    internal const string ProtocolVersion = "2025-11-25";

    internal const string Instructions =
        "Mensagens do Pocket Relay chegam como <channel source=\"pocket-relay\" chat_id=\"...\" sender=\"...\">: "
        + "o usuário escreveu pelo app de mensagens (ex.: Teams) e não vê o terminal. Responda sempre com a ferramenta "
        + "reply, passando o chat_id da tag e a resposta completa em texto; o que sai só no terminal não chega a ele.";

    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly string _socketPath;
    private readonly ChannelLaunch _launch;
    private readonly TimeSpan _reconnectDelay;
    private readonly SemaphoreSlim _outputLock = new(1, 1);
    private readonly SemaphoreSlim _relayLock = new(1, 1);
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Pertence à conexão em ConnectAndPumpAsync, que a libera.")]
    private NetworkStream? _relay;

    public ChannelServer(TextReader input, TextWriter output, string socketPath, ChannelLaunch launch, TimeSpan reconnectDelay)
    {
        _input = input;
        _output = output;
        _socketPath = socketPath;
        _launch = launch;
        _reconnectDelay = reconnectDelay;
    }

    /// <summary>Indica que a conexão com o Relay está aberta (usado pelos testes).</summary>
    internal bool RelayConnected => _relay is not null;

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var relay = _launch.Active ? Task.Run(() => KeepRelayAsync(stop.Token), CancellationToken.None) : Task.CompletedTask;
        try
        {
            while (await _input.ReadLineAsync(cancellationToken) is { } line)
            {
                if (ParseObject(line) is { } message)
                    await HandleAsync(message, cancellationToken);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await relay;
        }

        return 0;
    }

    internal async Task HandleAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var method = Text(message, "method");
        if (message["id"] is not { } id)
        {
            if (method == "notifications/claude/channel/permission_request" && _launch.Active && message["params"] is JsonObject request)
                _ = await SendToRelayAsync(PermissionRequestLine(request), cancellationToken);

            return;
        }

        if (method is null)
            return;

        JsonObject? result = method switch
        {
            "initialize" => InitializeResult(),
            "tools/list" => new JsonObject { ["tools"] = _launch.Active ? new JsonArray(ReplyTool()) : [] },
            "tools/call" => await CallToolAsync(message["params"] as JsonObject, cancellationToken),
            "ping" or "server/discover" => [],
            _ => null,
        };

        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
        if (result is null)
            response["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Método não suportado: {method}" };
        else
            response["result"] = result;

        await WriteMcpAsync(response, cancellationToken);
    }

    private JsonObject InitializeResult()
    {
        var capabilities = new JsonObject();
        if (_launch.Active)
        {
            capabilities["tools"] = new JsonObject();
            capabilities["experimental"] = new JsonObject
            {
                ["claude/channel"] = new JsonObject(),
                ["claude/channel/permission"] = new JsonObject(),
            };
        }

        var result = new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = capabilities,
            ["serverInfo"] = new JsonObject { ["name"] = ChannelLaunch.DefaultName, ["version"] = typeof(ChannelServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0" },
        };
        if (_launch.Active)
            result["instructions"] = Instructions;

        return result;
    }

    private static JsonObject ReplyTool() => new()
    {
        ["name"] = "reply",
        ["description"] = "Envia a resposta ao usuário no app de mensagens (Pocket Relay).",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "chat_id da tag <channel>." },
                ["text"] = new JsonObject { ["type"] = "string", ["description"] = "Resposta completa." },
            },
            ["required"] = new JsonArray("chat_id", "text"),
        },
    };

    private async Task<JsonObject> CallToolAsync(JsonObject? parameters, CancellationToken cancellationToken)
    {
        if (!_launch.Active || Text(parameters, "name") != "reply" || parameters?["arguments"] is not JsonObject arguments
            || Text(arguments, "text") is not { } text)
            return ToolResult("Ferramenta desconhecida ou sem texto.", error: true);

        var line = new JsonObject { ["type"] = "reply", ["chat_id"] = Text(arguments, "chat_id") ?? string.Empty, ["text"] = text };
        return await SendToRelayAsync(line, cancellationToken)
            ? ToolResult("sent", error: false)
            : ToolResult("O Pocket Relay está indisponível; a resposta não chegou ao app de mensagens.", error: true);
    }

    private static JsonObject ToolResult(string text, bool error)
    {
        var result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
        if (error)
            result["isError"] = true;

        return result;
    }

    private static JsonObject PermissionRequestLine(JsonObject request)
    {
        var line = new JsonObject { ["type"] = "permission_request" };
        foreach (var key in new[] { "request_id", "tool_name", "description", "input_preview" })
            line[key] = Text(request, key) ?? string.Empty;

        return line;
    }

    /// <summary>Mantém a conexão com o Relay: anuncia a sessão e repassa o que ele mandar ao Claude Code.</summary>
    private async Task KeepRelayAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ConnectAndPumpAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or SocketException or JsonException or ObjectDisposedException)
            {
                // Relay parado ou reiniciando: tenta de novo.
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await Task.Delay(_reconnectDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ConnectAndPumpAsync(CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), cancellationToken);
        var stream = new NetworkStream(socket, ownsSocket: false);
        await using (stream)
        {
            var open = new JsonObject
            {
                ["event"] = "ChannelOpen",
                ["payload"] = new JsonObject { ["session_id"] = _launch.SessionId, ["cwd"] = _launch.Folder, ["permission"] = true },
            };
            await stream.WriteAsync(Encoding.UTF8.GetBytes(open.ToJsonString() + "\n"), cancellationToken);
            _relay = stream;
            try
            {
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    if (ParseObject(line) is { } command)
                        await ForwardToClaudeAsync(command, cancellationToken);
                }
            }
            finally
            {
                await _relayLock.WaitAsync(CancellationToken.None);
                _relay = null;
                _ = _relayLock.Release();
            }
        }
    }

    /// <summary>Comando do Relay (mensagem ou veredito) vira notificação MCP para o Claude Code.</summary>
    internal async Task ForwardToClaudeAsync(JsonObject command, CancellationToken cancellationToken)
    {
        JsonObject? notification = Text(command, "type") switch
        {
            "message" when Text(command, "content") is { } content => new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/claude/channel",
                ["params"] = new JsonObject { ["content"] = content, ["meta"] = Meta(command["meta"] as JsonObject) },
            },
            "permission" when Text(command, "request_id") is { } requestId && Text(command, "behavior") is "allow" or "deny" => new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/claude/channel/permission",
                ["params"] = new JsonObject { ["request_id"] = requestId, ["behavior"] = Text(command, "behavior") },
            },
            _ => null,
        };

        if (notification is not null)
            await WriteMcpAsync(notification, cancellationToken);
    }

    /// <summary>Só chaves identificadoras com valor texto: o Claude Code descarta as outras.</summary>
    private static JsonObject Meta(JsonObject? meta)
    {
        var clean = new JsonObject();
        foreach (var (key, value) in meta ?? [])
        {
            if (key.Length > 0 && key.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')
                && value is JsonValue text && text.TryGetValue<string>(out var content))
                clean[key] = content;
        }

        return clean;
    }

    private async Task<bool> SendToRelayAsync(JsonObject line, CancellationToken cancellationToken)
    {
        await _relayLock.WaitAsync(cancellationToken);
        try
        {
            if (_relay is not { } relay)
                return false;

            await relay.WriteAsync(Encoding.UTF8.GetBytes(line.ToJsonString() + "\n"), cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
        {
            return false;
        }
        finally
        {
            _ = _relayLock.Release();
        }
    }

    private async Task WriteMcpAsync(JsonObject message, CancellationToken cancellationToken)
    {
        await _outputLock.WaitAsync(cancellationToken);
        try
        {
            await _output.WriteLineAsync(message.ToJsonString().AsMemory(), cancellationToken);
            await _output.FlushAsync(cancellationToken);
        }
        finally
        {
            _ = _outputLock.Release();
        }
    }

    public void Dispose()
    {
        _input.Dispose();
        _output.Dispose();
        _outputLock.Dispose();
        _relayLock.Dispose();
    }

    private static JsonObject? ParseObject(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject? json, string property) =>
        json?[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
