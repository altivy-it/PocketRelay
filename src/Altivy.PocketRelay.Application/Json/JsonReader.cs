using System.Text.Json;

namespace Altivy.PocketRelay.Application.Json;

/// <summary>Leitura tolerante de propriedades de objetos JSON, comum a canais e agentes.</summary>
internal static class JsonReader
{
    /// <summary>Valor string da propriedade, ou <see langword="null"/> quando ausente ou de outro tipo.</summary>
    public static string? GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Indica se a propriedade existe com valor diferente de <c>null</c>.</summary>
    public static bool HasProperty(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;
}
