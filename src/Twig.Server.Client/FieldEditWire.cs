using System.Text.Json.Serialization;

namespace Twig;

internal sealed record FieldEditRequest(int Version, string? Operation, Guid Connection, string? Id,
    Guid? Handle = null, Dictionary<string, ItemReadField?>? Fields = null);

internal sealed record FieldEditReply(int Version, string Outcome, Guid? Handle = null,
    FieldEditReviewReply? Review = null, FieldEditObservationReply? Observation = null);

internal sealed record FieldEditReviewReply(string ItemType, Dictionary<string, ItemReadField> Requested,
    Dictionary<string, ItemReadField> Reviewed, Guid? LocalRevision, string Concurrency);

internal sealed record FieldEditObservationReply(string Original, bool InFlight, string Readback,
    Dictionary<string, ItemReadField> Fields, string Settlement);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(FieldEditRequest))]
[JsonSerializable(typeof(FieldEditReply))]
internal sealed partial class FieldEditJson : JsonSerializerContext;
