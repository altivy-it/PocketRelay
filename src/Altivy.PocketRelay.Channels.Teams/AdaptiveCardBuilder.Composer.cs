using System.Text.Json.Nodes;
using Altivy.PocketRelay.Application.Json;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Channels.Teams;

/// <summary>Chaves de <c>data</c> do cartao de composicao.</summary>
internal static class ComposerKeys
{
    public const string Token = "composerToken";
    public const string Decision = "decision";
    public const string Message = "message";
    public const string Command = "command";
}

/// <summary>Botoes do cartao de composicao.</summary>
internal static class ComposerDecisions
{
    /// <summary>Envia o texto digitado (mensagem ao agente ou comando).</summary>
    public const string Send = "send";

    /// <summary>Atalho para um comando fixo.</summary>
    public const string Shortcut = "shortcut";

    /// <summary>Atalhos oferecidos; somente estes comandos sao aceitos pelo botao.</summary>
    public static IReadOnlyList<(string Title, string Command)> Shortcuts { get; } =
    [
        ("Sessões", "/sessoes"),
        ("Status", "/status"),
        ("Parar", "/parar"),
        ("Terminal", "/terminal"),
        ("Ajuda", "/ajuda"),
    ];
}

internal sealed partial class AdaptiveCardBuilder
{
    /// <summary>
    /// Cartao que aguarda uma mensagem ou comando do usuario: campo de texto, <b>Enviar</b> e atalhos.
    /// Publicado como <c>relay.kind = interaction</c>, igual aos pedidos, e respondido por <c>{responder, data}</c>.
    /// </summary>
    public JsonObject BuildComposer(string token, AgentSession? active, DateTimeOffset expiresAt, bool away = false)
    {
        var body = new JsonArray(TextBlock("Pocket Relay", bold: true));
        if (active is null)
        {
            body.Append(TextBlock("Nenhuma sessão ativa. Exemplo: /nova ~/projetos/api", bold: false));
        }
        else
        {
            body.Append(new JsonObject
            {
                ["type"] = "FactSet",
                ["facts"] = new JsonArray(
                    Fact("Sessão", active.ShortId),
                    Fact("Agente", active.Agent),
                    Fact("Pasta", active.Folder),
                    Fact("Estado", $"{active.Status} ({(active.Owner == SessionOwner.Terminal ? "terminal" : "relay")})")),
            });
        }

        if (away)
            body.Append(TextBlock("Modo ausente ligado: avisos e aprovações das sessões do terminal chegam aqui (/presente desliga).", bold: false));

        body.Append(new JsonObject
        {
            ["type"] = "Input.Text",
            ["id"] = ComposerKeys.Message,
            ["isMultiline"] = true,
            ["placeholder"] = "Mensagem para o agente ou /comando (ex.: /ajuda)",
        });
        body.Append(Note($"Aberto até {expiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC. Somente o usuário autorizado é atendido."));

        var actions = new JsonArray(ComposerSubmit("Enviar", token, ComposerDecisions.Send, command: null));
        foreach (var (title, command) in ComposerDecisions.Shortcuts)
            actions.Append(ComposerSubmit(title, token, ComposerDecisions.Shortcut, command));

        return Envelope(Card(body, actions), CardKinds.Interaction, 1, 1);
    }

    private static JsonObject ComposerSubmit(string title, string token, string decision, string? command)
    {
        var data = new JsonObject { [ComposerKeys.Token] = token, [ComposerKeys.Decision] = decision };
        if (command is not null)
            data[ComposerKeys.Command] = command;

        return new JsonObject { ["type"] = "Action.Submit", ["title"] = title, ["data"] = data };
    }
}
