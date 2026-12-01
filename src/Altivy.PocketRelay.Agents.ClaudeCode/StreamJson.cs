using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Configuration;

namespace Altivy.PocketRelay.Agents.ClaudeCode;

/// <summary>
/// Protocolo stream-json do Claude Code (<c>claude -p</c>), conferido com a versao 2.1.332:
/// linha de comando, mensagens enviadas pelo host e respostas aos pedidos de permissao.
/// </summary>
internal static class StreamJson
{
    public const string InitializeRequestId = "relay-init";

    /// <summary>Mensagem padrao enviada ao CLI quando a permissao e recusada.</summary>
    public const string DeniedMessage = "Recusado pelo usuário no Pocket Relay.";

    /// <summary>Mensagem enviada quando ninguem responde ao pedido dentro do prazo.</summary>
    public const string ExpiredMessage = "Sem resposta no prazo; recusado pelo Pocket Relay.";

    /// <summary>
    /// Argumentos do processo. <c>--permission-prompt-tool stdio</c> e o <c>initialize</c> fazem os
    /// pedidos de permissao chegarem ao host; sem eles o CLI recusa sozinho (falha fechada).
    /// </summary>
    /// <param name="options">Configuracao do conector.</param>
    /// <param name="agentSessionId">Id da conversa no Claude Code.</param>
    /// <param name="resume">Verdadeiro para retomar a conversa existente (<c>--resume</c>).</param>
    public static IReadOnlyList<string> Arguments(ClaudeCodeOptions options, string agentSessionId, bool resume)
    {
        List<string> arguments =
        [
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--permission-prompts", "host",
            "--permission-mode", "manual",
            "--permission-prompt-tool", "stdio",
            "--setting-sources", options.SettingSources,
            resume ? "--resume" : "--session-id", agentSessionId,
        ];
        if (!string.IsNullOrWhiteSpace(options.Model))
            arguments.AddRange(["--model", options.Model]);

        return arguments;
    }

    public static JsonObject Initialize() => ControlRequest(InitializeRequestId, new JsonObject { ["subtype"] = "initialize", ["hooks"] = null });

    public static JsonObject Interrupt(string requestId) => ControlRequest(requestId, new JsonObject { ["subtype"] = "interrupt" });

    public static JsonObject UserMessage(string text) => new()
    {
        ["type"] = "user",
        ["message"] = new JsonObject { ["role"] = "user", ["content"] = text },
    };

    /// <summary>Permite a ferramenta com a entrada original, sem alteracoes.</summary>
    public static JsonObject Allow(string requestId, JsonNode? input) =>
        ControlResponse(requestId, new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input?.DeepClone() ?? new JsonObject() });

    public static JsonObject Deny(string requestId, string message) =>
        ControlResponse(requestId, new JsonObject { ["behavior"] = "deny", ["message"] = message });

    /// <summary>Resposta de erro a um pedido de controle que o Relay nao trata.</summary>
    public static JsonObject Error(string requestId, string message) => new()
    {
        ["type"] = "control_response",
        ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = requestId, ["error"] = message },
    };

    private static JsonObject ControlRequest(string requestId, JsonObject request) => new()
    {
        ["type"] = "control_request",
        ["request_id"] = requestId,
        ["request"] = request,
    };

    private static JsonObject ControlResponse(string requestId, JsonObject response) => new()
    {
        ["type"] = "control_response",
        ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = requestId, ["response"] = response },
    };
}
