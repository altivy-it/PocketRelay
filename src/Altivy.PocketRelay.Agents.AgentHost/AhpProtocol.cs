using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altivy.PocketRelay.Agents.AgentHost;

/// <summary>Nomes de metodos, canais e acoes do Agent Host Protocol (AHP 1.0.0) usados pelo adaptador.</summary>
internal static class AhpProtocol
{
    public const string ProtocolVersion = "1.0.0";
    public const string RootChannel = "ahp-root://";
    public const string TokenQueryParameter = "tkn";

    public const string InitializeMethod = "initialize";
    public const string UnsubscribeMethod = "unsubscribe";
    public const string ListSessionsMethod = "listSessions";
    public const string SessionScheme = "ahp-session:/";
    public const string ChatScheme = "ahp-chat:/";
    public const string SubscribeMethod = "subscribe";
    public const string DispatchActionMethod = "dispatchAction";
    public const string ActionNotification = "action";

    /// <summary>
    /// Requisição do host para checar se o cliente está vivo: sem dados por 10 s o Agent Host manda
    /// <c>ping</c> e, sem resposta em mais 20 s, fecha a conexão.
    /// </summary>
    public const string PingMethod = "ping";

    public const string InputRequested = "chat/inputRequested";
    public const string InputCompleted = "chat/inputCompleted";
    public const string ToolCallStart = "chat/toolCallStart";
    public const string ToolCallReady = "chat/toolCallReady";
    public const string ToolCallConfirmed = "chat/toolCallConfirmed";
    public const string ToolCallComplete = "chat/toolCallComplete";
    public const string TurnStarted = "chat/turnStarted";
    public const string TurnComplete = "chat/turnComplete";
    public const string TurnCancelled = "chat/turnCancelled";
    public const string ChatError = "chat/error";
    public const string ResponsePart = "chat/responsePart";
    public const string Delta = "chat/delta";

    public const string PendingConfirmationStatus = "pending-confirmation";
}

/// <summary>Monta as acoes AHP que resolvem o pedido original na mesma conversa.</summary>
internal static class AhpActionFactory
{
    public static JsonObject InputCompleted(string requestId, string response, JsonObject? answers)
    {
        var action = new JsonObject
        {
            ["type"] = AhpProtocol.InputCompleted,
            ["requestId"] = requestId,
            ["response"] = response,
        };

        if (answers is not null)
            action["answers"] = answers;

        return action;
    }

    public static JsonObject ToolCallConfirmed(string turnId, string toolCallId, bool approved)
    {
        var action = new JsonObject
        {
            ["type"] = AhpProtocol.ToolCallConfirmed,
            ["turnId"] = turnId,
            ["toolCallId"] = toolCallId,
            ["approved"] = approved,
        };

        if (approved)
            action["confirmed"] = "user-action";
        else
            action["reason"] = "denied";

        return action;
    }

    /// <summary>
    /// Início de turno pelo cliente, no formato aceito pelo Agent Host 1.146.0 e 1.148.0 (S5-01), com o
    /// modelo do chat quando conhecido (<c>message.model</c>, como o VS Code envia).
    /// </summary>
    public static JsonObject TurnStarted(string turnId, string text, DateTimeOffset startedAt, JsonElement? model = null)
    {
        var message = new JsonObject { ["text"] = text, ["origin"] = new JsonObject { ["kind"] = "user" } };
        if (model is { ValueKind: JsonValueKind.Object } selected)
            message["model"] = JsonNode.Parse(selected.GetRawText());

        return new()
        {
            ["type"] = AhpProtocol.TurnStarted,
            ["turnId"] = turnId,
            ["startedAt"] = startedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["message"] = message,
        };
    }

    /// <summary>Interrompe o turno em andamento.</summary>
    public static JsonObject TurnCancelled(string turnId) => new()
    {
        ["type"] = AhpProtocol.TurnCancelled,
        ["turnId"] = turnId,
    };

    public static JsonObject Initialize(string clientId, string clientVersion) => new()
    {
        ["channel"] = AhpProtocol.RootChannel,
        ["protocolVersions"] = new JsonArray(AhpProtocol.ProtocolVersion),
        ["clientId"] = clientId,
        ["clientInfo"] = new JsonObject { ["name"] = "relay", ["version"] = clientVersion },
    };

    public static JsonObject Subscribe(string channel) => new() { ["channel"] = channel };

    public static JsonObject Dispatch(string channel, long clientSeq, JsonObject action) => new()
    {
        ["channel"] = channel,
        ["clientSeq"] = clientSeq,
        ["action"] = action,
    };
}
