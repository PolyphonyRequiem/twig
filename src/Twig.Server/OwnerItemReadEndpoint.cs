using System.Text;
using System.Text.Json;
using Twig.Core;

namespace Twig.Server;

internal static class OwnerItemReadEndpoint
{
    internal static async Task ServeAsync(Stream client, string json,
        Func<Guid, string, CancellationToken, Task<Result<WorkItem>>> read, CancellationToken ct)
    {
        var reply = await ReadAsync(json, read, ct);
        var response = JsonSerializer.Serialize(reply, ItemReadJson.Default.ItemReadReply);
        if (Encoding.UTF8.GetByteCount(response) > CommandProtocol.MaximumBytes)
            response = JsonSerializer.Serialize(Refuse("unavailable"), ItemReadJson.Default.ItemReadReply);
        await CommandProtocol.WriteAsync(client, FrameKind.ItemReadReply, response, ct);
    }

    private static async Task<ItemReadReply> ReadAsync(string json,
        Func<Guid, string, CancellationToken, Task<Result<WorkItem>>> read, CancellationToken ct)
    {
        ItemReadRequest? request;
        try { request = JsonSerializer.Deserialize(json, ItemReadJson.Default.ItemReadRequest); }
        catch (JsonException) { return Refuse("invalid-request"); }
        if (request is not { Version: > 0, Id: { } id } || request.Connection == Guid.Empty || !ItemReadWire.ValidId(id))
            return Refuse("invalid-request");
        if (request.Version != ItemReadWire.Version)
            return Refuse("unsupported-version");

        var result = await read(request.Connection, id, ct);
        if (!result.IsSuccess)
            return Refuse(result.Error.Code switch
            {
                ErrorCode.InvalidInput => "invalid-request",
                ErrorCode.NotFound => "not-found",
                ErrorCode.PolicyViolation or ErrorCode.Conflict => "denied",
                ErrorCode.Unsupported or ErrorCode.Unavailable or ErrorCode.SchemaChanged or ErrorCode.DigestMismatch
                    or ErrorCode.Partial or ErrorCode.Indeterminate or ErrorCode.StorageUnavailable => "unavailable",
                _ => throw new InvalidDataException("Unrecognized item read outcome."),
            });
        var item = result.Value;
        if (item.Key is not { Provider: { } provider, ResourceScope: { } scope } || item.Key.NativeId != id)
            return Refuse("unavailable");
        return new(ItemReadWire.Version, "found", new(request.Connection, provider.Value, scope, id, item.Type,
            item.Revision?.Token, item.Fields.ToDictionary(pair => pair.Key, pair => ToWire(pair.Value), StringComparer.Ordinal)));
    }

    private static ItemReadReply Refuse(string outcome) => new(ItemReadWire.Version, outcome, null);

    internal static ItemReadField ToWire(FieldValue field)
    {
        var json = ItemReadJson.Default;
        return field.Kind switch
        {
            FieldKind.Null => new("null", JsonSerializer.SerializeToElement<string?>(null, json.String), null),
            FieldKind.Text => Text("text"),
            FieldKind.Html => Text("html"),
            FieldKind.Markdown => Text("markdown"),
            FieldKind.Identity => Text("identity"),
            FieldKind.Raw => Text("raw", field.DataType),
            FieldKind.Integer => new("integer", JsonSerializer.SerializeToElement(field.Number, json.Decimal), null),
            FieldKind.Decimal => new("decimal", JsonSerializer.SerializeToElement(field.Number, json.Decimal), null),
            FieldKind.Boolean => new("boolean", JsonSerializer.SerializeToElement(field.Boolean, json.Boolean), null),
            FieldKind.Instant => new("instant", JsonSerializer.SerializeToElement(field.Instant, json.DateTimeOffset), null),
            FieldKind.StringList => new("string-list", JsonSerializer.SerializeToElement(field.Values.ToArray(), json.StringArray), null),
            _ => throw new InvalidDataException("Unrecognized item field kind."),
        };

        ItemReadField Text(string kind, string? dataType = null) => new(kind,
            JsonSerializer.SerializeToElement(field.Text ?? throw new InvalidDataException("Missing item field text."), json.String), dataType);
    }
}
