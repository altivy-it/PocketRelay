using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altivy.PocketRelay.Agents.Hooks;

/// <summary>Pedido do cliente <c>pocket-relay-hook</c>: o evento do Claude Code e o JSON recebido no stdin.</summary>
internal sealed record HookRequest(string Event, JsonObject Payload)
{
    public string? Text(string property) =>
        Payload[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

/// <summary>Resposta ao cliente: <c>allow</c>/<c>deny</c> decidem o pedido; <c>none</c> deixa com o terminal.</summary>
internal sealed record HookResponse(string Decision, string? Message = null)
{
    public static HookResponse None { get; } = new(HookDecisions.None);
}

internal static class HookDecisions
{
    public const string Allow = "allow";
    public const string Deny = "deny";
    public const string None = "none";
}

internal static class HookEvents
{
    public const string PermissionRequest = "PermissionRequest";
    public const string Notification = "Notification";
    public const string Stop = "Stop";

    /// <summary>Não é hook: o <c>pocket-relay-hook channel</c> abre uma conexão que fica aberta enquanto a sessão durar.</summary>
    public const string ChannelOpen = "ChannelOpen";
}

/// <summary>
/// Protocolo do socket: uma linha JSON por pedido (<c>{"event": ..., "payload": {...}}</c>) e uma
/// linha JSON de resposta (<c>{"decision": ..., "message": ...}</c>). O cliente mantém a conexão
/// aberta enquanto espera; fechar a conexão desiste do pedido.
/// </summary>
internal static class HookProtocol
{
    /// <summary>Tamanho máximo de um pedido (a entrada de uma ferramenta pode ser um arquivo inteiro).</summary>
    public const int MaxRequestBytes = 8 * 1024 * 1024;

    public static HookRequest? ParseRequest(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is not JsonObject root
                || root["event"] is not JsonValue name || !name.TryGetValue<string>(out var hookEvent)
                || root["payload"] is not JsonObject payload)
                return null;

            return new HookRequest(hookEvent, (JsonObject)payload.DeepClone());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string FormatResponse(HookResponse response)
    {
        var json = new JsonObject { ["decision"] = response.Decision };
        if (response.Message is not null)
            json["message"] = response.Message;

        return json.ToJsonString();
    }
}
