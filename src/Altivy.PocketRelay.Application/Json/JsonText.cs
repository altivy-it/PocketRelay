using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altivy.PocketRelay.Application.Json;

/// <summary>
/// Entrada de ferramenta legível no canal: um único campo de texto vira o próprio texto; campos
/// simples viram <c>nome: valor</c> por linha; o resto vira JSON indentado. Sempre completo.
/// </summary>
internal static class JsonText
{
    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    public static string Pretty(JsonNode? node)
    {
        if (node is null)
            return string.Empty;

        if (node is JsonObject input && input.Count == 1 && input.First().Value is JsonValue only && only.TryGetValue<string>(out var single))
            return single;

        var builder = new StringBuilder();
        if (node is JsonObject fields && fields.All(field => field.Value is JsonValue))
        {
            foreach (var (key, value) in fields)
                _ = builder.Append(key).Append(": ").AppendLine(Scalar(value));

            return builder.ToString().TrimEnd();
        }

        return node.ToJsonString(s_indented);
    }

    private static string Scalar(JsonNode? value) => value switch
    {
        JsonValue text when text.TryGetValue<string>(out var s) => s,
        null => "null",
        _ => value.ToJsonString(),
    };

    /// <summary>
    /// Acrescenta um nó ao array pela sobrecarga sem reflexão (<c>Add(JsonNode)</c>), compatível com
    /// Native AOT. Com um <c>JsonObject</c>, o compilador escolheria <c>Add&lt;T&gt;(T)</c>, que usa reflexão.
    /// </summary>
    public static void Append(this JsonArray array, JsonNode? node) => array.Add(node);
}
