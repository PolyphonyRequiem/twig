using System.Text.Json;
using System.Text.Json.Serialization;

namespace Twig;

internal sealed record ItemReadRequest([property: JsonRequired] int Version,
    [property: JsonRequired] Guid Connection, [property: JsonRequired] string? Id);

internal sealed record ItemReadReply(int Version, string Outcome, ItemReadItem? Item);

internal sealed record ItemReadItem(Guid Connection, string Provider, string ResourceScope, string Id, string Type,
    string? Revision, Dictionary<string, ItemReadField> Fields);

internal sealed record ItemReadField(string Kind, JsonElement Value, string? DataType);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ItemReadRequest))]
[JsonSerializable(typeof(ItemReadReply))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(DateTimeOffset))]
internal sealed partial class ItemReadJson : JsonSerializerContext;

internal static class ItemReadWire
{
    internal const int Version = 1;
    internal static bool ValidId(string? id) =>
        id is { Length: > 0 and <= 256 } && id == id.Trim() && !id.Any(char.IsControl);

    internal static ItemReadReply DecodeReply(string json)
    {
        var reply = JsonSerializer.Deserialize(json, ItemReadJson.Default.ItemReadReply);
        if (reply is not { Version: Version } || !(reply.Outcome switch
            {
                "found" => reply.Item is { } item && item.Connection != Guid.Empty && ValidId(item.Id)
                    && !string.IsNullOrWhiteSpace(item.Provider) && !string.IsNullOrWhiteSpace(item.ResourceScope)
                    && !string.IsNullOrWhiteSpace(item.Type) && item.Fields is not null
                    && item.Fields.All(pair => !string.IsNullOrWhiteSpace(pair.Key) && ValidField(pair.Value)),
                "invalid-request" or "unsupported-version" or "denied" or "not-found" or "unavailable"
                    => reply.Item is null,
                _ => false,
            }))
            throw new InvalidDataException("Invalid typed item read reply.");
        return reply;
    }

    internal static bool ValidField(ItemReadField? field) => field is { } value && (value.Kind, value.Value.ValueKind) switch
    {
        ("null", JsonValueKind.Null) => value.DataType is null,
        ("text" or "html" or "markdown" or "identity", JsonValueKind.String) => value.DataType is null,
        ("instant", JsonValueKind.String) => value.DataType is null && value.Value.TryGetDateTimeOffset(out _),
        ("integer", JsonValueKind.Number) => value.DataType is null && value.Value.TryGetInt64(out _),
        ("decimal", JsonValueKind.Number) => value.DataType is null && value.Value.TryGetDecimal(out _),
        ("boolean", JsonValueKind.True or JsonValueKind.False) => value.DataType is null,
        ("string-list", JsonValueKind.Array) => value.DataType is null
            && value.Value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String),
        ("raw", JsonValueKind.String) => !string.IsNullOrWhiteSpace(value.DataType),
        _ => false,
    };
}
