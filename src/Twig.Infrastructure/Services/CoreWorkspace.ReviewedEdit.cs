using System.Collections.Immutable;
using Twig.Core;
using Model = Twig.Core.Core;

namespace Twig.Infrastructure.Services;

internal sealed record ReviewedFieldPlan(Plan Plan, FieldValues Dependencies);

internal sealed partial class CoreWorkspace
{
    internal async Task<Result<ReviewedFieldPlan>> ReviewFieldsAsync(Guid handle, WorkItem item, FieldValues changes,
        string capture, CancellationToken ct)
    {
        if (item.Revision is null || !item.Key.BelongsTo(connection) || changes.Count == 0
            || provider is not IOriginalUpdateProvider)
            return Result<ReviewedFieldPlan>.Fail(ErrorCode.Unsupported, "The provider cannot review this revision-bound field edit.");
        var schema = await SchemaAsync(ct);
        if (!schema.IsSuccess) return Result<ReviewedFieldPlan>.Fail(schema.Error);
        var dependencies = Model.FieldEditDependencies(schema.Value, item, changes);
        if (!dependencies.IsSuccess) return Result<ReviewedFieldPlan>.Fail(dependencies.Error);
        var policy = await policies.CaptureAsync(connection, nativeActor, schema.Value, ct);
        if (!policy.IsSuccess) return Result<ReviewedFieldPlan>.Fail(policy.Error);
        var snapshot = await SnapshotAsync(ct);
        if (!snapshot.IsSuccess) return Result<ReviewedFieldPlan>.Fail(snapshot.Error);
        var state = snapshot.Value;
        var op = new Op(handle.ToString("D"), OpKind.Batch, item.Key, item.Revision, changes, concurrency: Concurrency);
        var binding = new ReviewBinding(handle, storeInstance, nativeActor, capture);
        Plan Build() => new(connection, schema.Value.Fingerprint, state.Version, [op],
            policy.Value.Document.Identity, policy.Value.Document.Revision, binding);
        var checkedPolicy = await CheckPolicyAsync(Build(), schema.Value, policy.Value, ct,
            captureGraph: graph => binding = binding with { Graph = graph });
        if (!checkedPolicy.IsSuccess) return Result<ReviewedFieldPlan>.Fail(checkedPolicy.Error);
        var plan = Build();
        var validation = Model.Validate(plan, schema.Value, Copy(state, state.Version,
            items: state.Items.Where(value => value.Key != item.Key).Append(item)), provider.Capabilities);
        return validation.IsEmpty ? Result<ReviewedFieldPlan>.Ok(new(plan, dependencies.Value))
            : Result<ReviewedFieldPlan>.Fail(validation[0]);
    }

    internal async Task<Result<WorkItem>> ObserveReviewedItemAsync(ItemKey key, CancellationToken ct)
    {
        var observed = await ObserveItemsAsync([key], ct);
        if (!observed.IsSuccess) return Result<WorkItem>.Fail(observed.Error);
        return observed.Value is { Complete: true, Continuation: null, Items: [var item] } && item.Key == key
            ? Result<WorkItem>.Ok(item)
            : Result<WorkItem>.Fail(ErrorCode.Unavailable, "The exact item could not be observed.");
    }

    internal Task<Result<CoreExecution>> ExecuteReviewedEditAsync(Plan plan, Guid handle, IReviewedEditDispatch dispatch,
        CancellationToken ct)
        => ApplyCoreAsync(plan, ct, deferSeedDelivery: true, new(handle, handle, OwnsTargetClaims: false),
            new FieldEditBarrier(dispatch), admitCapture: null);

    internal async Task<Result<OriginalFieldEffect>> ObserveReviewedEffectAsync(Plan plan, Guid attempt,
        SubmissionDispatch? dispatch, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(ct);
        if (!snapshot.IsSuccess) return Result<OriginalFieldEffect>.Fail(snapshot.Error);
        var row = snapshot.Value.Journal.SingleOrDefault(r => r.Digest == plan.Digest && r.Operation == 0);
        if (row is null || row.Status == OpStatus.Planned)
            return Result<OriginalFieldEffect>.Ok(dispatch is null ? OriginalFieldEffect.NotDispatched : OriginalFieldEffect.Uncertain);
        if (row.Attempt != attempt)
            return Result<OriginalFieldEffect>.Fail(ErrorCode.Indeterminate, "The original attempt cannot be correlated.");
        if (dispatch is null)
            return Result<OriginalFieldEffect>.Ok(row.Status == OpStatus.Applying
                ? OriginalFieldEffect.NotDispatched : OriginalFieldEffect.Uncertain);
        if (row.Status == OpStatus.Applying && provider is IOriginalUpdateProvider qualified)
        {
            var evidence = await qualified.ObserveDispatchedFieldEditAsync(plan, attempt,
                dispatch.ToCore(), ct);
            if (!evidence.IsSuccess && evidence.Error.Code == ErrorCode.PolicyViolation)
                return Result<OriginalFieldEffect>.Fail(evidence.Error);
            return Result<OriginalFieldEffect>.Ok(evidence.IsSuccess ? Classify(evidence.Value) : OriginalFieldEffect.Uncertain);
        }
        if (row.Receipts.IsEmpty)
            return Result<OriginalFieldEffect>.Ok(OriginalFieldEffect.Uncertain);
        return Result<OriginalFieldEffect>.Ok(Classify(row.Receipts[0]));

        static OriginalFieldEffect Classify(Receipt receipt) => receipt.Status switch
        {
            OpStatus.Applied or OpStatus.Verified or OpStatus.Partial => OriginalFieldEffect.Acknowledged,
            OpStatus.Failed when receipt.Error?.Code is ErrorCode.Conflict or ErrorCode.SchemaChanged => OriginalFieldEffect.ReviewRequired,
            OpStatus.Failed => OriginalFieldEffect.Rejected,
            OpStatus.Indeterminate or OpStatus.Applying or OpStatus.Planned => OriginalFieldEffect.Uncertain,
            _ => throw new InvalidDataException("Unknown original effect status."),
        };
    }

    private sealed class FieldEditBarrier(IReviewedEditDispatch dispatch) : IOriginalUpdateBarrier
    {
        public Task OpenAsync(Plan plan, Guid attempt, OriginalDispatch request, CancellationToken ct)
            => dispatch.OpenAsync(SubmissionDispatch.From(request), ct);

        public Task WitnessCreateAsync(Plan plan, Guid attempt, OriginalResponse response, CancellationToken ct)
            => throw new InvalidOperationException("The reviewed field edit cannot create an item.");
    }
}

internal interface IReviewedEditDispatch
{
    Task OpenAsync(SubmissionDispatch evidence, CancellationToken ct);
}

internal sealed record SubmissionDispatch(string Method, string Target, string PayloadHash, string Actor, string Context)
{
    internal static SubmissionDispatch From(OriginalDispatch request)
        => new(request.Method, request.Target, request.PayloadHash, request.Actor, request.Context);

    internal OriginalDispatch ToCore(string? responseHash = null)
        => new(Method, Target, PayloadHash, Actor, Context, responseHash);
}

internal enum OriginalFieldEffect { NotDispatched, ReviewRequired, Acknowledged, Rejected, Uncertain }
