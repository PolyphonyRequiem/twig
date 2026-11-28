using System.Text;
using System.Text.Json;
using Twig.Core;

namespace Twig.Server;

internal static class OwnerSeedPublicationEndpoint
{
    private const int Version = 1;

    internal static async Task ServeAsync(Stream client, string json, ReviewedSeedPublications seeds, CancellationToken ct)
    {
        var result = await ExecuteAsync(json, seeds, ct);
        var serialized = JsonSerializer.Serialize(result, SeedPublicationJson.Default.SeedPublicationReply);
        if (Encoding.UTF8.GetByteCount(serialized) > CommandProtocol.MaximumBytes)
            serialized = JsonSerializer.Serialize(Refuse("unavailable"), SeedPublicationJson.Default.SeedPublicationReply);
        await CommandProtocol.WriteAsync(client, FrameKind.SeedPublicationReply, serialized, ct);
    }

    private static async Task<SeedPublicationReply> ExecuteAsync(string json, ReviewedSeedPublications seeds, CancellationToken ct)
    {
        SeedPublicationRequest? request;
        try { request = JsonSerializer.Deserialize(json, SeedPublicationJson.Default.SeedPublicationRequest); }
        catch (JsonException) { return Refuse("invalid-request"); }
        if (request is not { Version: > 0 } || request.Connection == Guid.Empty || request.LocalId.Version != 7)
            return Refuse("invalid-request");
        if (request.Version != Version) return Refuse("unsupported-version");
        var target = new SeedPublicationTarget(request.Connection, request.LocalId);
        switch (request)
        {
            case { Operation: "prepare", Handle: null }:
                var prepared = await seeds.PrepareAsync(target, ct);
                if (!prepared.IsSuccess) return RefuseError(prepared.Error);
                var plan = prepared.Value;
                if (plan.Review is not { } review || plan.Operations is not [{ Kind: OpKind.Create, Type: { } itemType } create])
                    throw new InvalidDataException("Missing reviewed seed create.");
                return new(Version, "prepared", review.Revision, new(itemType, Fields(create.Fields), Fields(create.CreateEvidence),
                    create.Other is { } parent && create.Relation is { } relation ? Link(relation, parent, false) : null,
                    create.Resource is { } resource ? new(resource.Relation, resource.Target, resource.Name, resource.Comment) : null,
                    create.Links.Select(link => Link(link.Relation, link.Other, link.Remove)).ToArray()));
            case { Operation: "submit", Handle: { } handle } when handle != Guid.Empty:
                var submitted = await seeds.SubmitAsync(target, handle, ct);
                if (!submitted.IsSuccess) return RefuseError(submitted.Error);
                return new(Version, submitted.Value switch
                {
                    SeedAdmission.Admitted => "admitted",
                    SeedAdmission.AlreadyAdmitted => "already-admitted",
                    _ => throw new InvalidDataException("Unknown seed admission."),
                }, handle);
            case { Operation: "observe", Handle: { } handle } when handle != Guid.Empty:
                var observed = await seeds.ObserveAsync(target, handle, ct);
                if (!observed.IsSuccess) return RefuseError(observed.Error);
                var observation = observed.Value;
                return new(Version, "observed", handle, Observation: new(observation.Effect switch
                {
                    SeedEffect.NotDispatched => "not-dispatched",
                    SeedEffect.Acknowledged => "acknowledged",
                    SeedEffect.Rejected => "rejected",
                    SeedEffect.Uncertain => "uncertain",
                    _ => throw new InvalidDataException("Unknown original seed effect."),
                }, observation.InFlight, observation.AttributedKey is null ? "inconclusive" : "attributed",
                    observation.Settlement switch
                    {
                        SeedSettlement.Unresolved => "unresolved",
                        SeedSettlement.Preserved => "preserved",
                        SeedSettlement.Settled => "settled",
                        _ => throw new InvalidDataException("Unknown seed settlement."),
                    }, observation.AttributedKey is { } key ? Key(key) : null));
            default:
                return Refuse("invalid-request");
        }
    }

    private static Dictionary<string, ItemReadField> Fields(FieldValues values)
        => values.ToDictionary(pair => pair.Key, pair => OwnerItemReadEndpoint.ToWire(pair.Value), StringComparer.Ordinal);

    private static SeedPublicationLinkReply Link(string relation, ItemKey target, bool remove)
        => target.IsLocal ? new(relation, target.LocalId, null, remove) : new(relation, null, Key(target), remove);

    private static SeedPublicationKeyReply Key(ItemKey key)
        => key is { Provider.Value: var provider, ResourceScope: { } scope, NativeId: { } id }
            ? new(provider, scope, id) : throw new InvalidDataException("A provider-issued key is required.");

    private static SeedPublicationReply Refuse(string outcome) => new(Version, outcome);

    private static SeedPublicationReply RefuseError(Error error) => Refuse(error.Code switch
    {
        ErrorCode.InvalidInput => "invalid-request",
        ErrorCode.NotFound => "not-found",
        ErrorCode.PolicyViolation => "denied",
        ErrorCode.Conflict or ErrorCode.SchemaChanged => "review-required",
        ErrorCode.Unsupported => "unsupported",
        ErrorCode.Unavailable or ErrorCode.DigestMismatch or ErrorCode.Partial
            or ErrorCode.Indeterminate or ErrorCode.StorageUnavailable => "unavailable",
        _ => throw new InvalidDataException("Unknown seed publication refusal."),
    });
}
