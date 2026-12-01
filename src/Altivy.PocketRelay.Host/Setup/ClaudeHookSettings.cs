using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altivy.PocketRelay.Host.Setup;

/// <summary>
/// Hooks do Claude Code (<c>~/.claude/settings.json</c>) que chamam o <c>pocket-relay-hook</c>
/// (docs/agentes/claude-code.md). Junta e remove só as entradas do Pocket Relay; os outros hooks
/// e chaves do arquivo ficam como estão.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class ClaudeHookSettings
{
    public const string Command = "\"$HOME/.local/bin/pocket-relay-hook\"";

    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    /// <summary>Eventos e prazos; o do <c>PermissionRequest</c> precisa passar do <c>RequestTimeToLive</c>.</summary>
    public static IReadOnlyList<(string Event, int TimeoutSeconds)> Events(TimeSpan requestTimeToLive) =>
    [
        ("PermissionRequest", (int)requestTimeToLive.TotalSeconds + 60),
        ("Notification", 10),
        ("Stop", 10),
    ];

    public static JsonObject Load(string path) =>
        File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } text
            ? JsonNode.Parse(text) as JsonObject ?? throw new InvalidOperationException($"{path} não é um objeto JSON.")
            : [];

    public static string Serialize(JsonObject settings) => settings.ToJsonString(s_indented) + "\n";

    /// <summary>Indica que algum evento já chama o <c>pocket-relay-hook</c>.</summary>
    public static bool HasHooks(JsonObject settings) =>
        settings["hooks"] is JsonObject hooks && hooks.Any(pair => pair.Value is JsonArray entries && entries.Any(IsRelayEntry));

    /// <summary>Acrescenta as entradas que faltam; devolve os eventos alterados.</summary>
    public static IReadOnlyList<string> Merge(JsonObject settings, TimeSpan requestTimeToLive)
    {
        if (settings["hooks"] is not JsonObject hooks)
        {
            hooks = [];
            settings["hooks"] = hooks;
        }

        List<string> changed = [];
        foreach (var (name, timeout) in Events(requestTimeToLive))
        {
            if (hooks[name] is not JsonArray entries)
            {
                entries = [];
                hooks[name] = entries;
            }

            if (entries.Any(IsRelayEntry))
                continue;

            var hook = new JsonObject { ["type"] = "command", ["command"] = Command, ["timeout"] = timeout };
            entries.Add((JsonNode)new JsonObject { ["hooks"] = new JsonArray(hook) });
            changed.Add(name);
        }

        return changed;
    }

    /// <summary>Remove as entradas do Pocket Relay (e eventos que ficarem vazios); devolve se alterou.</summary>
    public static bool Remove(JsonObject settings)
    {
        if (settings["hooks"] is not JsonObject hooks)
            return false;

        var changed = false;
        foreach (var name in hooks.Select(pair => pair.Key).ToList())
        {
            if (hooks[name] is not JsonArray entries)
                continue;

            var relay = entries.Where(IsRelayEntry).ToList();
            foreach (var entry in relay)
                _ = entries.Remove(entry);

            if (relay.Count == 0)
                continue;

            changed = true;
            if (entries.Count == 0)
                _ = hooks.Remove(name);
        }

        if (changed && hooks.Count == 0)
            _ = settings.Remove("hooks");

        return changed;
    }

    private static bool IsRelayEntry(JsonNode? entry) =>
        entry?.ToJsonString().Contains(InstallLayout.HookExecutable, StringComparison.Ordinal) == true;
}
