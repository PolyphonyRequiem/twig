using System.Text;
using System.Text.Json;
using Twig.Core;
using Twig.Infrastructure.Services;

namespace Twig.Server;

internal static class OwnerFieldEditEndpoint
{
    internal const int Version = 1;

    internal static async Task ServeAsync(Stream client, string json, ReviewedFieldEdits edits, CancellationToken ct)
    {
        var result = await ExecuteAsync(json, edits, ct);
        var serialized = JsonSerializer.Serialize(result, FieldEditJson.Default.FieldEditReply);
        if (Encoding.UTF8.GetByteCount(serialized) > CommandProtocol.MaximumBytes)
            serialized = JsonSerializer.Serialize(new FieldEditReply(Version, "unavailable"), FieldEditJson.Default.FieldEditReply);
        await CommandProtocol.WriteAsync(client, FrameKind.FieldEditReply, serialized, ct);
    }

    internal static async Task<FieldEditReply> ExecuteAsync(string json, ReviewedFieldEdits edits, CancellationToken ct)
    {
        FieldEditRequest? request;
        try { request = JsonSerializer.Deserialize(json, FieldEditJson.Default.FieldEditRequest); }
        catch (JsonException) { return Refuse("invalid-request"); }
        if (request is not { Version: > 0, Id: { } id } || request.Connection == Guid.Empty || !ItemReadWire.ValidId(id))
            return Refuse("invalid-request");
        if (request.Version != Version) return Refuse("unsupported-version");
        var target = new ReviewedEditTarget(request.Connection, id);
        switch (request)
        {
            case { Operation: "prepare", Handle: null, Fields: { Count: > 0 and <= 100 } fields }:
                var changes = FieldValues.Empty;
                foreach (var (reference, value) in fields)
                {
                    if (!ItemReadWire.ValidId(reference) || value is not { } field || !ItemReadWire.ValidField(field)
                        || field.Kind == "raw" || field.Kind == "identity" && !ItemReadWire.ValidId(field.Value.GetString()))
                        return Refuse("invalid-request");
                    changes = changes.Set(reference, ToCore(field));
                }
                var reviewed = await edits.PrepareAsync(target, changes, ct);
                if (!reviewed.IsSuccess) return RefuseError(reviewed.Error);
                var review = reviewed.Value;
                return new(Version, "prepared", review.Handle, new(review.ItemType, Fields(review.Requested), Fields(review.Reviewed),
                    review.LocalRevision, review.Concurrency switch
                    {
                        ConcurrencyMode.ExactRevision => "atomic-revision-guard",
                        ConcurrencyMode.ObservedNonAtomic => "observed-non-atomic",
                        _ => throw new InvalidDataException("Unknown reviewed edit concurrency mode."),
                    }));
            case { Operation: "submit", Handle: { } handle, Fields: null } when handle != Guid.Empty:
                var admitted = await edits.SubmitAsync(target, handle, ct);
                if (!admitted.IsSuccess) return RefuseError(admitted.Error);
                return new(Version, admitted.Value switch
                {
                    FieldEditAdmission.Admitted => "admitted",
                    FieldEditAdmission.AlreadyAdmitted => "already-admitted",
                    _ => throw new InvalidDataException("Unknown reviewed edit admission."),
                }, handle);
            case { Operation: "observe", Handle: { } handle, Fields: null } when handle != Guid.Empty:
                var result = await edits.ObserveAsync(target, handle, ct);
                if (!result.IsSuccess) return RefuseError(result.Error);
                var observation = result.Value;
                return new(Version, "observed", handle, Observation: new(
                    observation.Original switch
                    {
                        OriginalFieldEffect.NotDispatched => "not-dispatched",
                        OriginalFieldEffect.ReviewRequired => "review-required",
                        OriginalFieldEffect.Acknowledged => "acknowledged",
                        OriginalFieldEffect.Rejected => "rejected",
                        OriginalFieldEffect.Uncertain => "uncertain",
                        _ => throw new InvalidDataException("Unknown original effect."),
                    }, observation.InFlight, observation.Readback switch
                    {
                        FieldEditReadback.Confirmed => "confirmed",
                        FieldEditReadback.Different => "different",
                        FieldEditReadback.Inconclusive => "inconclusive",
                        _ => throw new InvalidDataException("Unknown field edit readback."),
                    }, Fields(observation.Observations), observation.Settlement switch
                    {
                        FieldEditSettlement.NoLocalRevision => "no-local-revision",
                        FieldEditSettlement.NotSettled => "not-settled",
                        FieldEditSettlement.Settled => "settled",
                        FieldEditSettlement.Preserved => "preserved",
                        _ => throw new InvalidDataException("Unknown field edit settlement."),
                    }));
            default:
                return Refuse("invalid-request");
        }
    }

    private static Dictionary<string, ItemReadField> Fields(FieldValues values) =>
        values.ToDictionary(pair => pair.Key, pair => OwnerItemReadEndpoint.ToWire(pair.Value), StringComparer.Ordinal);

    private static FieldValue ToCore(ItemReadField value) => value.Kind switch
    {
        "null" => FieldValue.Null,
        "text" => FieldValue.String(Text(value.Value)),
        "html" => FieldValue.RichText(Text(value.Value), FieldKind.Html),
        "markdown" => FieldValue.RichText(Text(value.Value), FieldKind.Markdown),
        "identity" => FieldValue.Identity(Text(value.Value)),
        "integer" => FieldValue.Integer(value.Value.GetInt64()),
        "decimal" => FieldValue.Decimal(value.Value.GetDecimal()),
        "boolean" => FieldValue.Bool(value.Value.GetBoolean()),
        "instant" => FieldValue.At(value.Value.GetDateTimeOffset()),
        "string-list" => FieldValue.Strings(value.Value.EnumerateArray().Select(Text)),
        _ => throw new InvalidDataException("Unknown authored field kind."),
    };

    private static string Text(JsonElement value) => value.GetString() ?? throw new InvalidDataException("Missing authored text.");

    private static FieldEditReply Refuse(string outcome) => new(Version, outcome);

    private static FieldEditReply RefuseError(Error error) => Refuse(error.Code switch
    {
        ErrorCode.InvalidInput => "invalid-request",
        ErrorCode.NotFound => "not-found",
        ErrorCode.PolicyViolation => "denied",
        ErrorCode.Conflict or ErrorCode.SchemaChanged => "review-required",
        ErrorCode.Unsupported => "unsupported",
        ErrorCode.Unavailable or ErrorCode.DigestMismatch or ErrorCode.Partial
            or ErrorCode.Indeterminate or ErrorCode.StorageUnavailable => "unavailable",
        _ => throw new InvalidDataException("Unknown field edit refusal."),
    });
}
