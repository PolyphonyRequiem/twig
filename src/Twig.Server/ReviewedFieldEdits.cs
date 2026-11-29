using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Twig.Core;
using Twig.Infrastructure.Auth;
using Twig.Infrastructure.Services;
using Twig.Store.Sqlite;

namespace Twig.Server;

internal sealed record ReviewedEditTarget(Guid Connection, string Item);
internal sealed record PreparedFieldEdit(Guid Handle, string ItemType, FieldValues Requested, FieldValues Reviewed, Guid? LocalRevision,
    ConcurrencyMode Concurrency);
internal enum FieldEditAdmission { Admitted, AlreadyAdmitted }
internal enum FieldEditReadback { Confirmed, Different, Inconclusive }
internal enum FieldEditSettlement { NoLocalRevision, NotSettled, Settled, Preserved }
internal sealed record ObservedFieldEdit(Guid Handle, OriginalFieldEffect Original, bool InFlight, FieldEditReadback Readback,
    FieldValues Observations, FieldEditSettlement Settlement);

internal sealed record FieldEditDefinition(string Authority, string Actor, string ItemType, PlanData Review, FieldData[] Dependencies,
    Guid? LocalRevision, bool WholeLocalEdit);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(FieldEditDefinition))]
[JsonSerializable(typeof(PlanData))]
[JsonSerializable(typeof(SubmissionDispatch))]
internal sealed partial class ReviewedEditStorageJson : JsonSerializerContext;

internal sealed class ReviewedEditSource(CoreWorkspace workspace, NativeSourceStamp stamp, SqliteStore store,
    Func<CancellationToken, Task<Result<bool>>> revalidate, IDisposable? lease = null) : IDisposable
{
    internal CoreWorkspace Workspace { get; } = workspace;
    internal NativeSourceStamp Stamp { get; } = stamp;
    internal SqliteStore Store { get; } = store;
    internal Task<Result<bool>> RevalidateAsync(CancellationToken ct) => revalidate(ct);
    public void Dispose() => lease?.Dispose();
}

internal sealed class ReviewedFieldEdits(
    Func<Guid, CancellationToken, Task<Result<ReviewedEditSource>>> open,
    ILogger<ReviewedFieldEdits> log, CancellationToken stopping = default)
{
    private static ReviewedEditStorageJson Json => ReviewedEditStorageJson.Default;
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> inFlight = new();

    internal Task DrainAsync() => Task.WhenAll(inFlight.Values.Select(work => work.Task));

    internal async Task<Result<PreparedFieldEdit>> PrepareAsync(ReviewedEditTarget target, FieldValues changes, CancellationToken ct)
    {
        var acquired = await open(target.Connection, ct);
        if (!acquired.IsSuccess) return Result<PreparedFieldEdit>.Fail(acquired.Error);
        using var source = acquired.Value;
        var item = await ReadAuthorizedAsync(source, target, ct);
        if (!item.IsSuccess) return Result<PreparedFieldEdit>.Fail(item.Error);
        var state = await source.Workspace.SnapshotAsync(ct);
        if (!state.IsSuccess) return Result<PreparedFieldEdit>.Fail(state.Error);
        var draft = state.Value.RetainedItems.OfType<LocalEdits>().SingleOrDefault(d => d.Key == item.Value.Key);
        var whole = draft is not null && draft.Type == item.Value.Type && draft.Changes.Equals(changes);
        if (whole && draft is not null)
        {
            var merged = Twig.Core.Core.Merge(draft, item.Value);
            if (!merged.IsSuccess || !merged.Value.Conflicts.IsEmpty)
                return Result<PreparedFieldEdit>.Fail(ErrorCode.Conflict, "The retained edit baseline conflicts with the provider observation.");
        }
        var handle = Guid.NewGuid();
        var reviewed = await source.Workspace.ReviewFieldsAsync(handle, item.Value, changes, source.Workspace.OwnerCapture(draft), ct);
        if (!reviewed.IsSuccess) return Result<PreparedFieldEdit>.Fail(reviewed.Error);
        var current = await source.RevalidateAsync(ct);
        if (!current.IsSuccess || !current.Value) return Result<PreparedFieldEdit>.Fail(AccessError(current));
        var definition = new FieldEditDefinition(source.Stamp.AuthorityStamp, source.Stamp.PrincipalId, item.Value.Type,
            PlanData.From(reviewed.Value.Plan), FieldData.From(reviewed.Value.Dependencies), draft?.CaptureRevision, whole);
        var saved = await source.Store.SaveFieldReviewAsync(handle, JsonSerializer.Serialize(definition, Json.FieldEditDefinition), ct);
        if (!saved.IsSuccess || !saved.Value)
            return Result<PreparedFieldEdit>.Fail(saved.IsSuccess ? new(ErrorCode.StorageUnavailable, "The review was not retained.") : saved.Error);
        return Result<PreparedFieldEdit>.Ok(new(handle, item.Value.Type, changes, reviewed.Value.Dependencies, draft?.CaptureRevision,
            source.Workspace.Concurrency));
    }

    internal async Task<Result<FieldEditAdmission>> SubmitAsync(ReviewedEditTarget target, Guid handle, CancellationToken ct)
    {
        var acquired = await open(target.Connection, ct);
        if (!acquired.IsSuccess) return Result<FieldEditAdmission>.Fail(acquired.Error);
        using var source = acquired.Value;
        var observed = await ReadAuthorizedAsync(source, target, ct);
        if (!observed.IsSuccess) return Result<FieldEditAdmission>.Fail(observed.Error);
        var original = await ReadOriginalAsync(source, observed.Value.Key, handle, ct);
        if (!original.IsSuccess) return Result<FieldEditAdmission>.Fail(original.Error);
        if (original.Value.Row.Admitted) return Result<FieldEditAdmission>.Ok(FieldEditAdmission.AlreadyAdmitted);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!inFlight.TryAdd(handle, completion))
            return Result<FieldEditAdmission>.Fail(ErrorCode.Unavailable, "Original admission is in progress; observe the known handle.");
        var owned = false;
        try
        {
            var admitted = await source.Store.AdmitFieldEditAsync(handle, ct);
            if (!admitted.IsSuccess) return Result<FieldEditAdmission>.Fail(admitted.Error);
            if (!admitted.Value) return Result<FieldEditAdmission>.Ok(FieldEditAdmission.AlreadyAdmitted);
            owned = true;
            _ = Task.Run(() => RunOwnedAsync(target, handle, completion));
            return Result<FieldEditAdmission>.Ok(FieldEditAdmission.Admitted);
        }
        finally
        {
            if (!owned) Release(handle, completion);
        }
    }

    internal async Task<Result<ObservedFieldEdit>> ObserveAsync(ReviewedEditTarget target, Guid handle, CancellationToken ct)
    {
        var acquired = await open(target.Connection, ct);
        if (!acquired.IsSuccess) return Result<ObservedFieldEdit>.Fail(acquired.Error);
        using var source = acquired.Value;
        var item = await ReadAuthorizedAsync(source, target, ct);
        if (!item.IsSuccess) return Result<ObservedFieldEdit>.Fail(item.Error);
        var original = await ReadOriginalAsync(source, item.Value.Key, handle, ct);
        if (!original.IsSuccess) return Result<ObservedFieldEdit>.Fail(original.Error);
        var running = inFlight.ContainsKey(handle);
        if (!running)
        {
            original = await ReadOriginalAsync(source, item.Value.Key, handle, ct);
            if (!original.IsSuccess) return Result<ObservedFieldEdit>.Fail(original.Error);
            running = inFlight.ContainsKey(handle);
        }
        var (row, definition, review) = original.Value;
        var effect = running ? OriginalFieldEffect.Uncertain : row.ReviewRequired
            ? OriginalFieldEffect.ReviewRequired : OriginalFieldEffect.NotDispatched;
        if (!running && !row.ReviewRequired && row.Plan is { } storedPlan)
        {
            var plan = Deserialize(storedPlan, Json.PlanData).ToCore();
            var requestedEdit = review.Operations.Single();
            if (plan.Connection != review.Connection || plan.Review?.Revision != handle
                || plan.Operations is not [{ Kind: OpKind.Batch } attempted] || attempted.Item != requestedEdit.Item
                || !attempted.Fields.Equals(requestedEdit.Fields))
                return Result<ObservedFieldEdit>.Fail(ErrorCode.Indeterminate, "The original field edit could not be correlated.");
            var dispatch = row.Dispatch is null ? null : Deserialize(row.Dispatch, Json.SubmissionDispatch);
            var evidence = await source.Workspace.ObserveReviewedEffectAsync(plan, handle, dispatch, ct);
            if (!evidence.IsSuccess) return Result<ObservedFieldEdit>.Fail(evidence.Error);
            effect = evidence.Value;
        }
        // Verify current item access again and report a readback made after inspecting the original.
        item = await ReadAuthorizedAsync(source, target, ct);
        if (!item.IsSuccess) return Result<ObservedFieldEdit>.Fail(item.Error);
        var requested = review.Operations.Single().Fields;
        var observed = new FieldValues(requested.Keys.Where(key => item.Value.Fields.TryGetValue(key, out var value)
            && value.Kind != FieldKind.Raw).Select(key => KeyValuePair.Create(key, item.Value.Fields[key])));
        var readback = observed.Count != requested.Count ? FieldEditReadback.Inconclusive
            : observed.Equals(requested) ? FieldEditReadback.Confirmed : FieldEditReadback.Different;
        var settlement = definition.LocalRevision is null ? FieldEditSettlement.NoLocalRevision : FieldEditSettlement.NotSettled;
        if (row.Settled)
            settlement = FieldEditSettlement.Settled;
        else if (!running && row.Dispatch is not null && definition.LocalRevision is { } revision && definition.WholeLocalEdit
            && readback == FieldEditReadback.Confirmed && effect is OriginalFieldEffect.Acknowledged or OriginalFieldEffect.Uncertain)
        {
            var settled = await source.Store.SettleFieldEditAsync(source.Stamp.Connection, handle, item.Value.Key,
                draft => draft.CaptureRevision == revision && source.Workspace.OwnerCapture(draft) == review.Review?.Capture, ct);
            if (!settled.IsSuccess) return Result<ObservedFieldEdit>.Fail(settled.Error);
            settlement = settled.Value ? FieldEditSettlement.Settled : FieldEditSettlement.Preserved;
        }
        return Result<ObservedFieldEdit>.Ok(new(handle, effect, running, readback, observed, settlement));
    }

    private async Task RunOwnedAsync(ReviewedEditTarget target, Guid handle, TaskCompletionSource completion)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var result = await ExecuteAsync(target, handle, deadline.Token);
            if (!result.IsSuccess)
                log.LogWarning("Original reviewed field edit stopped with {ErrorCode}; observe the original handle.", result.Error.Code);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            log.LogWarning("Original reviewed field edit was interrupted; observe the original handle.");
        }
        catch (ConnectionBindingResolutionException)
        {
            log.LogWarning("Original reviewed field edit could not acquire its connection; observe the original handle.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            log.LogWarning("Original reviewed field edit could not complete ({Failure}); observe the original handle.", ex.GetType().Name);
        }
        finally { Release(handle, completion); }
    }

    private void Release(Guid handle, TaskCompletionSource completion)
    {
        inFlight.TryRemove(handle, out _);
        completion.SetResult();
    }

    private async Task<Result<bool>> ExecuteAsync(ReviewedEditTarget target, Guid handle, CancellationToken ct)
    {
        var acquired = await open(target.Connection, ct);
        if (!acquired.IsSuccess) return Result<bool>.Fail(acquired.Error);
        using var source = acquired.Value;
        var item = await ReadAuthorizedAsync(source, target, ct);
        if (!item.IsSuccess) return Result<bool>.Fail(item.Error);
        var original = await ReadOriginalAsync(source, item.Value.Key, handle, ct);
        if (!original.IsSuccess) return Result<bool>.Fail(original.Error);
        var (row, definition, review) = original.Value;
        if (!row.Admitted || row.Plan is not null || row.ReviewRequired)
            return Result<bool>.Fail(ErrorCode.Conflict, "The original cannot be started again.");
        var workspace = source.Workspace;
        var state = await workspace.SnapshotAsync(ct);
        if (!state.IsSuccess) return Result<bool>.Fail(state.Error);
        var capture = workspace.OwnerCapture(state.Value.RetainedItems.SingleOrDefault(d => d.Key == item.Value.Key));
        var frozen = review.Review ?? throw new InvalidDataException("Missing reviewed field edit binding.");
        if (capture != frozen.Capture || item.Value.Type != definition.ItemType)
            return await source.Store.RefuseFieldReviewAsync(handle, ct);
        var rechecked = await workspace.ReviewFieldsAsync(handle, item.Value, review.Operations.Single().Fields, capture, ct);
        if (!rechecked.IsSuccess)
            return await source.Store.RefuseFieldReviewAsync(handle, ct);
        var plan = rechecked.Value.Plan;
        if (!rechecked.Value.Dependencies.Equals(FieldData.ToCore(definition.Dependencies))
            || plan.SchemaFingerprint != review.SchemaFingerprint || plan.PolicyIdentity != review.PolicyIdentity
            || plan.PolicyRevision != review.PolicyRevision || plan.Review is not { } current || !frozen.Graph.SequenceEqual(current.Graph)
            || plan.Operations.Single().Concurrency != review.Operations.Single().Concurrency)
            return await source.Store.RefuseFieldReviewAsync(handle, ct);
        var bound = await source.Store.BindFieldPlanAsync(handle, JsonSerializer.Serialize(PlanData.From(plan), Json.PlanData), ct);
        if (!bound.IsSuccess || !bound.Value)
            return Result<bool>.Fail(bound.IsSuccess ? new(ErrorCode.Conflict, "The original plan was already bound.") : bound.Error);
        var applied = await workspace.ExecuteReviewedEditAsync(plan, handle, new Dispatch(source, handle, item.Value.Key, capture), ct);
        var error = applied.IsSuccess ? applied.Value.Error : applied.Error;
        if (error is null) return Result<bool>.Ok(true);
        if (error.Code is ErrorCode.Conflict or ErrorCode.SchemaChanged or ErrorCode.Unavailable)
        {
            var refused = await source.Store.RefuseFieldReviewAsync(handle, ct);
            if (!refused.IsSuccess) return refused;
        }
        return Result<bool>.Fail(error);
    }

    private static async Task<Result<WorkItem>> ReadAuthorizedAsync(ReviewedEditSource source, ReviewedEditTarget target, CancellationToken ct)
    {
        if (target.Connection == Guid.Empty || target.Connection != source.Stamp.StoreInstance)
            return Result<WorkItem>.Fail(ErrorCode.PolicyViolation, "The target is not authorized.");
        var connection = source.Stamp.Connection;
        var item = await source.Workspace.ObserveReviewedItemAsync(ItemKey.Remote(connection.Provider, connection.ResourceScope, target.Item), ct);
        if (!item.IsSuccess) return item;
        var current = await source.RevalidateAsync(ct);
        return current.IsSuccess && current.Value ? item : Result<WorkItem>.Fail(AccessError(current));
    }

    private static Error AccessError(Result<bool> current) => current.IsSuccess || current.Error.Code == ErrorCode.Conflict
        ? new(ErrorCode.PolicyViolation, "Current authority could not be established.") : current.Error;

    private static async Task<Result<(ReviewedEditRow Row, FieldEditDefinition Definition, Plan Review)>> ReadOriginalAsync(
        ReviewedEditSource source, ItemKey key, Guid handle, CancellationToken ct)
    {
        var row = await source.Store.ReadFieldEditAsync(handle, ct);
        if (!row.IsSuccess) return Result<(ReviewedEditRow, FieldEditDefinition, Plan)>.Fail(row.Error);
        var definition = Deserialize(row.Value.Review, Json.FieldEditDefinition);
        var plan = definition.Review.ToCore();
        return definition.Authority == source.Stamp.AuthorityStamp && definition.Actor == source.Stamp.PrincipalId
            && plan.Connection == source.Stamp.Connection && plan.Operations is [{ Kind: OpKind.Batch } op] && op.Item == key
            && plan.Review is { } binding && binding.Revision == handle && binding.Store == source.Stamp.StoreInstance
            && binding.Actor == definition.Actor
            ? Result<(ReviewedEditRow, FieldEditDefinition, Plan)>.Ok((row.Value, definition, plan))
            : Result<(ReviewedEditRow, FieldEditDefinition, Plan)>.Fail(ErrorCode.PolicyViolation, "The original is not authorized.");
    }

    private static T Deserialize<T>(string text, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
        => JsonSerializer.Deserialize(text, type) ?? throw new InvalidDataException("Missing reviewed edit evidence.");

    private sealed class Dispatch(ReviewedEditSource source, Guid handle, ItemKey key, string capture) : IReviewedEditDispatch
    {
        public async Task OpenAsync(SubmissionDispatch evidence, CancellationToken ct)
        {
            var opened = await source.Store.OpenFieldDispatchAsync(source.Stamp.Connection, handle, key,
                draft => source.Workspace.OwnerCapture(draft) == capture,
                JsonSerializer.Serialize(evidence, Json.SubmissionDispatch), ct);
            if (!opened.IsSuccess || !opened.Value)
                throw new IOException("The original dispatch barrier was not opened.");
        }
    }
}
