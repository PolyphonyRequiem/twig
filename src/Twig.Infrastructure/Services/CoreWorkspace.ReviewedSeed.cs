using Twig.Core;

namespace Twig.Infrastructure.Services;

internal abstract record OriginalSeedEvidence
{
    private OriginalSeedEvidence() { }
    internal sealed record Uncertain : OriginalSeedEvidence;
    internal sealed record Rejected : OriginalSeedEvidence;
    internal sealed record Acknowledged(ItemKey Key, bool Verified) : OriginalSeedEvidence;
}

internal interface IReviewedSeedDispatch
{
    Task OpenAsync(SubmissionDispatch request, CancellationToken ct);
    Task WitnessAsync(string responseHash, CancellationToken ct);
}

internal sealed partial class CoreWorkspace
{
    // Typed seed captures are bare revision UUIDs; legacy review captures bind content or a capture list.
    private static bool IsReviewedSeedPlan(Plan plan)
        => plan.Operations is [{ Kind: OpKind.Create, Item.IsLocal: true }]
            && plan.Review is { } review && Guid.TryParseExact(review.Capture, "D", out var revision) && revision != Guid.Empty;

    private static Error SeedPublicationOwnerOnly()
        => new(ErrorCode.Conflict, "Use the typed seed publication handle to observe this original; generic recovery cannot resume or settle it.");

    internal static string? ReviewedSeedCapture(RetainedItem draft)
        => draft is Seed { CaptureRevision: { } revision } && revision != Guid.Empty ? revision.ToString("D") : null;

    internal Task<Result<bool>> SettleReviewedSeedAsync(Plan plan, CancellationToken ct)
        => IsReviewedSeedPlan(plan) && plan.Review is { } review && plan.Operations is [var create]
            ? SettleVerifiedDraftsAsync(plan, [new(create.Item, review.Capture)], ReviewedSeedCapture, ct)
            : Task.FromResult(Result<bool>.Fail(ErrorCode.Indeterminate, "Settlement requires the exact original seed review."));

    internal async Task<Result<bool>> AdmitSeedSourceAsync(CancellationToken ct)
    {
        var current = await provider.DiscoverSchemaAsync(connection, ct);
        return current.IsSuccess ? Result<bool>.Ok(true) : Result<bool>.Fail(current.Error);
    }

    internal Task<Result<CoreExecution>> ExecuteReviewedSeedAsync(Plan plan, Guid handle, IReviewedSeedDispatch dispatch,
        CancellationToken ct)
        => ApplyCoreAsync(plan, ct, deferSeedDelivery: true, new(handle, handle, OwnsTargetClaims: false),
            new SeedBarrier(plan, handle, dispatch), admitCapture: null);

    internal async Task<Result<OriginalSeedEvidence>> ObserveReviewedSeedAsync(Plan plan, Guid handle,
        SubmissionDispatch dispatch, string? responseHash, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(ct);
        if (!snapshot.IsSuccess) return Result<OriginalSeedEvidence>.Fail(snapshot.Error);
        var row = snapshot.Value.Journal.SingleOrDefault(r => r.Digest == plan.Digest && r.Operation == 0);
        if (row?.Attempt != handle || provider is not IOriginalUpdateProvider qualified
            || plan.Operations is not [{ Kind: OpKind.Create } create])
            return Uncertain();

        var observed = await qualified.ObserveDispatchedCreateAsync(plan, handle, dispatch.ToCore(responseHash), ct);
        if (!observed.IsSuccess)
            return observed.Error.Code == ErrorCode.PolicyViolation ? Result<OriginalSeedEvidence>.Fail(observed.Error) : Uncertain();
        var receipt = observed.Value;
        if (receipt.Digest != plan.Digest || receipt.Attempt != handle || receipt.Operation != 0)
            return Uncertain();
        if (receipt.Status == OpStatus.Failed)
            return Result<OriginalSeedEvidence>.Ok(new OriginalSeedEvidence.Rejected());
        if (receipt.Status is not (OpStatus.Applied or OpStatus.Partial or OpStatus.Verified)
            || receipt.PublishedKey is not { IsLocal: false } key || !key.BelongsTo(connection))
            return Uncertain();

        var permitted = await ObserveReviewedItemAsync(key, ct);
        if (!permitted.IsSuccess) return Result<OriginalSeedEvidence>.Fail(permitted.Error);
        if (receipt.Status == OpStatus.Applied || row.CanRecheckAcknowledgedCreate)
        {
            var acknowledgement = receipt.Status == OpStatus.Applied ? receipt : row.Receipts[0];
            var verified = await qualified.VerifyOriginalAsync(plan, acknowledgement, ct);
            if (!verified.IsSuccess && verified.Error.Code == ErrorCode.PolicyViolation)
                return Result<OriginalSeedEvidence>.Fail(verified.Error);
            if (verified.IsSuccess) receipt = verified.Value;
        }
        if (receipt.Status != OpStatus.Verified)
            return Result<OriginalSeedEvidence>.Ok(new OriginalSeedEvidence.Acknowledged(key, Verified: false));
        snapshot = await SnapshotAsync(ct);
        if (!snapshot.IsSuccess) return Result<OriginalSeedEvidence>.Fail(snapshot.Error);
        return snapshot.Value.VerifiedSeedTarget(connection, create.Item, plan.Digest, 0) == key
            ? Result<OriginalSeedEvidence>.Ok(new OriginalSeedEvidence.Acknowledged(key, Verified: true)) : Uncertain();

        static Result<OriginalSeedEvidence> Uncertain() => Result<OriginalSeedEvidence>.Ok(new OriginalSeedEvidence.Uncertain());
    }

    private sealed class SeedBarrier(Plan original, Guid handle, IReviewedSeedDispatch dispatch) : IOriginalUpdateBarrier
    {
        public Task OpenAsync(Plan plan, Guid attempt, OriginalDispatch request, CancellationToken ct)
        {
            CheckOriginal(plan, attempt);
            return dispatch.OpenAsync(SubmissionDispatch.From(request), ct);
        }

        public Task WitnessCreateAsync(Plan plan, Guid attempt, OriginalResponse response, CancellationToken ct)
        {
            CheckOriginal(plan, attempt);
            return dispatch.WitnessAsync(response.Fingerprint(), ct);
        }

        private void CheckOriginal(Plan plan, Guid attempt)
        {
            if (attempt != handle || plan.Digest != original.Digest || plan.Operations is not [{ Kind: OpKind.Create }])
                throw new InvalidDataException("Missing exact original seed binding.");
        }
    }
}
