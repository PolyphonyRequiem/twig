using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Twig.Core;
using Twig.Infrastructure.Auth;
using Twig.Infrastructure.Services;
using Twig.Store.Sqlite;

namespace Twig.Server;

internal sealed record SeedPublicationTarget(Guid Connection, Guid LocalId);
internal sealed record SeedReviewDefinition(string Authority, PlanData Plan);
internal enum SeedAdmission { Admitted, AlreadyAdmitted }
internal enum SeedEffect { Uncertain, NotDispatched, Acknowledged, Rejected }
internal enum SeedSettlement { Unresolved, Preserved, Settled }
internal sealed record ObservedSeedPublication(SeedEffect Effect, bool InFlight, SeedSettlement Settlement, ItemKey? AttributedKey = null);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SeedReviewDefinition))]
[JsonSerializable(typeof(SubmissionDispatch))]
internal sealed partial class SeedPublicationStorageJson : JsonSerializerContext;

internal sealed class ReviewedSeedPublications(
    Func<Guid, CancellationToken, Task<Result<ReviewedEditSource>>> open,
    ILogger<ReviewedSeedPublications> log, CancellationToken stopping = default)
{
    private static SeedPublicationStorageJson Json => SeedPublicationStorageJson.Default;
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> inFlight = new();

    internal Task DrainAsync() => Task.WhenAll(inFlight.Values.Select(work => work.Task));

    internal async Task<Result<Plan>> PrepareAsync(SeedPublicationTarget target, CancellationToken ct)
    {
        var acquired = await OpenAuthorizedAsync(target, ct);
        if (!acquired.IsSuccess) return Result<Plan>.Fail(acquired.Error);
        using var source = acquired.Value;
        var handle = Guid.NewGuid();
        var preview = await source.Workspace.PreviewDraftAsync(ItemKey.Local(target.LocalId), ct,
            seedPublication: true, seedSubmission: handle);
        if (!preview.IsSuccess) return Result<Plan>.Fail(preview.Error);
        if (preview.Value.Plan is not { Review: not null } plan)
            return Result<Plan>.Fail(ErrorCode.Conflict, "The exact seed create could not be reviewed.");
        var current = await AuthorizeAsync(source, ct);
        if (!current.IsSuccess) return Result<Plan>.Fail(current.Error);
        var definition = new SeedReviewDefinition(source.Stamp.AuthorityStamp, PlanData.From(plan));
        var saved = await source.Store.SaveSeedReviewAsync(handle, target.LocalId,
            JsonSerializer.Serialize(definition, Json.SeedReviewDefinition), ct);
        return saved.IsSuccess && saved.Value ? Result<Plan>.Ok(plan)
            : Result<Plan>.Fail(saved.IsSuccess ? new(ErrorCode.StorageUnavailable, "The seed review was not retained.") : saved.Error);
    }

    internal async Task<Result<SeedAdmission>> SubmitAsync(SeedPublicationTarget target, Guid handle, CancellationToken ct)
    {
        var acquired = await OpenAuthorizedAsync(target, ct);
        if (!acquired.IsSuccess) return Result<SeedAdmission>.Fail(acquired.Error);
        using var source = acquired.Value;
        var key = ItemKey.Local(target.LocalId);
        var original = await ReadOriginalAsync(source, key, handle, ct);
        if (!original.IsSuccess) return Result<SeedAdmission>.Fail(original.Error);
        var permitted = await source.Workspace.AdmitSeedSourceAsync(ct);
        if (!permitted.IsSuccess) return Result<SeedAdmission>.Fail(permitted.Error);
        if (original.Value.Row.Admitted) return Result<SeedAdmission>.Ok(SeedAdmission.AlreadyAdmitted);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!inFlight.TryAdd(handle, completion))
            return Result<SeedAdmission>.Fail(ErrorCode.Unavailable, "Original admission is in progress; observe the known handle.");
        var owned = false;
        try
        {
            var admitted = await source.Store.AdmitSeedPublicationAsync(source.Stamp.Connection, handle, key,
                seed => source.Workspace.OwnerCapture(seed) == original.Value.Binding.Capture, ct);
            if (!admitted.IsSuccess) return Result<SeedAdmission>.Fail(admitted.Error);
            if (!admitted.Value) return Result<SeedAdmission>.Ok(SeedAdmission.AlreadyAdmitted);
            owned = true;
            _ = Task.Run(() => ExecuteOwnedAsync(target, handle, completion));
            return Result<SeedAdmission>.Ok(SeedAdmission.Admitted);
        }
        finally
        {
            if (!owned) Release(handle, completion);
        }
    }

    internal async Task<Result<ObservedSeedPublication>> ObserveAsync(SeedPublicationTarget target, Guid handle, CancellationToken ct)
    {
        var acquired = await OpenAuthorizedAsync(target, ct);
        if (!acquired.IsSuccess) return Result<ObservedSeedPublication>.Fail(acquired.Error);
        using var source = acquired.Value;
        var key = ItemKey.Local(target.LocalId);
        var original = await ReadOriginalAsync(source, key, handle, ct);
        if (!original.IsSuccess) return Result<ObservedSeedPublication>.Fail(original.Error);
        var permitted = await source.Workspace.AdmitSeedSourceAsync(ct);
        if (!permitted.IsSuccess) return Result<ObservedSeedPublication>.Fail(permitted.Error);
        var running = inFlight.ContainsKey(handle);
        if (!running)
        {
            original = await ReadOriginalAsync(source, key, handle, ct);
            if (!original.IsSuccess) return Result<ObservedSeedPublication>.Fail(original.Error);
            running = inFlight.ContainsKey(handle);
        }
        var (row, plan, binding) = original.Value;
        var observation = new ObservedSeedPublication(row.Dispatch is not null || running && row.Admitted
            ? SeedEffect.Uncertain : SeedEffect.NotDispatched, running && row.Admitted, SeedSettlement.Unresolved);
        if (!running && row.Dispatch is { } storedDispatch)
        {
            var dispatch = JsonSerializer.Deserialize(storedDispatch, Json.SubmissionDispatch)
                ?? throw new InvalidDataException("Missing original seed dispatch.");
            var evidence = await source.Workspace.ObserveReviewedSeedAsync(plan, handle, dispatch, row.ResponseHash, ct);
            if (!evidence.IsSuccess) return Result<ObservedSeedPublication>.Fail(evidence.Error);
            var proof = evidence.Value;
            observation = proof switch
            {
                OriginalSeedEvidence.Acknowledged acknowledged => observation with
                    { Effect = SeedEffect.Acknowledged, AttributedKey = acknowledged.Key },
                OriginalSeedEvidence.Rejected => observation with { Effect = SeedEffect.Rejected },
                OriginalSeedEvidence.Uncertain => observation,
                _ => throw new InvalidDataException("Unknown original seed effect."),
            };
            if (proof is OriginalSeedEvidence.Acknowledged { Verified: true })
            {
                var allowed = await AuthorizeAsync(source, ct);
                if (!allowed.IsSuccess) return Result<ObservedSeedPublication>.Fail(allowed.Error);
                var settled = await source.Workspace.SettleVerifiedDraftsAsync(plan, [new(key, binding.Capture)], ct);
                if (!settled.IsSuccess && settled.Error.Code != ErrorCode.Conflict)
                    return Result<ObservedSeedPublication>.Fail(settled.Error);
                observation = observation with { Settlement = settled.IsSuccess ? SeedSettlement.Settled : SeedSettlement.Preserved };
            }
        }
        var current = await AuthorizeAsync(source, ct);
        return current.IsSuccess ? Result<ObservedSeedPublication>.Ok(observation) : Result<ObservedSeedPublication>.Fail(current.Error);
    }

    private async Task ExecuteOwnedAsync(SeedPublicationTarget target, Guid handle, TaskCompletionSource completion)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var executed = await ExecuteAsync(target, handle, deadline.Token);
            var error = executed.IsSuccess ? executed.Value.Error : executed.Error;
            if (error is not null)
                log.LogWarning("Original seed publication stopped with {ErrorCode}; observe the original handle.", error.Code);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            log.LogWarning("Original seed publication was interrupted; observe the original handle.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or JsonException or ConnectionBindingResolutionException)
        {
            log.LogWarning("Original seed publication could not complete ({Failure}); observe the original handle.", ex.GetType().Name);
        }
        finally { Release(handle, completion); }
    }

    private async Task<Result<CoreExecution>> ExecuteAsync(SeedPublicationTarget target, Guid handle, CancellationToken ct)
    {
        var acquired = await OpenAuthorizedAsync(target, ct);
        if (!acquired.IsSuccess) return Result<CoreExecution>.Fail(acquired.Error);
        using var source = acquired.Value;
        var key = ItemKey.Local(target.LocalId);
        var original = await ReadOriginalAsync(source, key, handle, ct);
        if (!original.IsSuccess) return Result<CoreExecution>.Fail(original.Error);
        var (row, plan, binding) = original.Value;
        if (!row.Admitted || row.Dispatch is not null)
            return Result<CoreExecution>.Fail(ErrorCode.Conflict, "An original seed submission cannot be started again.");
        var checks = await source.Workspace.CheckPlanAsync(plan, ct);
        if (!checks.IsSuccess) return Result<CoreExecution>.Fail(checks.Error);
        if (!checks.Value.IsEmpty) return Result<CoreExecution>.Fail(checks.Value[0]);
        var permitted = await AuthorizeAsync(source, ct);
        if (!permitted.IsSuccess) return Result<CoreExecution>.Fail(permitted.Error);
        return await source.Workspace.ExecuteReviewedSeedAsync(plan, handle, new Dispatch(source, key, handle, binding.Capture), ct);
    }

    private void Release(Guid handle, TaskCompletionSource completion)
    {
        inFlight.TryRemove(handle, out _);
        completion.SetResult();
    }

    private async Task<Result<ReviewedEditSource>> OpenAuthorizedAsync(SeedPublicationTarget target, CancellationToken ct)
    {
        var acquired = await open(target.Connection, ct);
        if (!acquired.IsSuccess) return acquired;
        var source = acquired.Value;
        var authorized = false;
        try
        {
            if (source.Stamp.StoreInstance != target.Connection)
                return Result<ReviewedEditSource>.Fail(ErrorCode.PolicyViolation, "The original connection is not authorized.");
            var current = await AuthorizeAsync(source, ct);
            authorized = current.IsSuccess;
            return authorized ? acquired : Result<ReviewedEditSource>.Fail(current.Error);
        }
        finally { if (!authorized) source.Dispose(); }
    }

    private static async Task<Result<bool>> AuthorizeAsync(ReviewedEditSource source, CancellationToken ct)
    {
        var current = await source.RevalidateAsync(ct);
        if (current.IsSuccess && current.Value) return current;
        return current.IsSuccess || current.Error.Code == ErrorCode.Conflict
            ? Result<bool>.Fail(ErrorCode.PolicyViolation, "Current seed publication authority could not be established.") : current;
    }

    private static async Task<Result<(SeedPublicationRow Row, Plan Plan, ReviewBinding Binding)>> ReadOriginalAsync(
        ReviewedEditSource source, ItemKey key, Guid handle, CancellationToken ct)
    {
        var read = await source.Store.ReadSeedPublicationAsync(handle, ct);
        if (!read.IsSuccess) return Result<(SeedPublicationRow, Plan, ReviewBinding)>.Fail(read.Error);
        var definition = JsonSerializer.Deserialize(read.Value.Review, Json.SeedReviewDefinition)
            ?? throw new InvalidDataException("Missing original seed review.");
        var plan = definition.Plan.ToCore();
        return definition.Authority == source.Stamp.AuthorityStamp && plan.Connection == source.Stamp.Connection
            && plan.Operations is [{ Kind: OpKind.Create } create] && create.Item == key
            && plan.Review is { } binding && binding.Revision == handle && binding.Store == source.Stamp.StoreInstance
            && binding.Actor == source.Stamp.PrincipalId
            ? Result<(SeedPublicationRow, Plan, ReviewBinding)>.Ok((read.Value, plan, binding))
            : Result<(SeedPublicationRow, Plan, ReviewBinding)>.Fail(ErrorCode.PolicyViolation, "The original seed publication is not authorized.");
    }

    private sealed class Dispatch(ReviewedEditSource source, ItemKey key, Guid handle, string capture) : IReviewedSeedDispatch
    {
        public async Task OpenAsync(SubmissionDispatch request, CancellationToken ct)
        {
            var opened = await source.Store.OpenSeedDispatchAsync(source.Stamp.Connection, handle, key,
                seed => source.Workspace.OwnerCapture(seed) == capture,
                JsonSerializer.Serialize(request, Json.SubmissionDispatch), ct);
            if (!opened.IsSuccess || !opened.Value)
                throw new IOException("The original seed dispatch barrier was not opened.");
        }

        public async Task WitnessAsync(string responseHash, CancellationToken ct)
        {
            var witnessed = await source.Store.WitnessSeedResponseAsync(handle, responseHash, ct);
            if (!witnessed.IsSuccess || !witnessed.Value)
                throw new IOException("The original seed response could not be witnessed.");
        }
    }
}
