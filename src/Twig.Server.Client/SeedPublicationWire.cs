using System.Text.Json.Serialization;

namespace Twig;

internal sealed record SeedPublicationRequest(int Version, string? Operation, Guid Connection, Guid LocalId,
    Guid? Handle = null);

internal sealed record SeedPublicationReply(int Version, string Outcome, Guid? Handle = null,
    SeedPublicationReviewReply? Review = null, SeedPublicationObservationReply? Observation = null);

internal sealed record SeedPublicationReviewReply(string ItemType, Dictionary<string, ItemReadField> Fields,
    Dictionary<string, ItemReadField> CreateEvidence, SeedPublicationLinkReply? Parent, SeedPublicationResourceReply? Resource,
    SeedPublicationLinkReply[] Links);

internal sealed record SeedPublicationResourceReply(string Relation, string Target, string? Name, string? Comment);
internal sealed record SeedPublicationLinkReply(string Relation, Guid? LocalId, SeedPublicationKeyReply? Target, bool Remove);
internal sealed record SeedPublicationKeyReply(string Provider, string Scope, string Id);

internal sealed record SeedPublicationObservationReply(string Original, bool InFlight, string Evidence, string Settlement,
    SeedPublicationKeyReply? PublishedKey);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SeedPublicationRequest))]
[JsonSerializable(typeof(SeedPublicationReply))]
internal sealed partial class SeedPublicationJson : JsonSerializerContext;
