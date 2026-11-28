using System.Collections.Immutable;
using Twig.Core;
using Model = Twig.Core.Core;

namespace Twig.Providers.Native;

/// <summary>Same-machine native protocol boundary. Remote transport/authentication is not inferred.</summary>
public sealed class NativeProvider(NativeAuthority authority, IStore store) : IProvider, IOriginalUpdateProvider, IDisposable
{
    public const string ItemType = "Twig.Item";
    public const string Title = "Twig.Title";
    public const string Description = "Twig.Description";
    public const string StateField = "Twig.State";
    public Connection Connection => authority.Connection;
    public ProviderCapabilities Capabilities { get; } = new([OpKind.Create, OpKind.Batch], [], [], true, true);
    public void Dispose() { }

    public Task<Result<bool>> ValidateReadAccessAsync(Connection connection, CancellationToken ct)
        => Guard(connection, async () => { _ = await authority.Read(ct); return true; });

    public Task<Result<ProcessSchema>> DiscoverSchemaAsync(Connection connection, CancellationToken ct)
        => Guard(connection, async () => { _ = await authority.Read(ct); return Schema(); });

    private ProcessSchema Schema()
    {
        State[] states = [new("Open", StateCategory.Proposed), new("Active", StateCategory.InProgress), new("Closed", StateCategory.Completed)];
        return new(Connection, [new(ItemType, StateField,
            [new(Title, FieldKind.Text, Name: "Title"), new(Description, FieldKind.Markdown, Name: "Description"),
                new(StateField, FieldKind.Text, Name: "State")], states,
            states.SelectMany(from => states.Where(to => to != from).Select(to => new Transition(from.Name, to.Name))),
            [new(Title, RuleAction.Required, []), new(StateField, RuleAction.Required, []),
                new(StateField, RuleAction.Default, [], [FieldValue.String("Open")])],
            presentation: new("Twig item", "708090", null))], []);
    }

    public Task<Result<QueryPage>> ObserveQueryAsync(Connection connection, Query query, string? continuation, CancellationToken ct)
        => QueryAsync(connection, query, continuation, ct);

    public Task<Result<QueryPage>> QueryAsync(Connection connection, Query query, string? continuation, CancellationToken ct)
        => Guard(connection, async () =>
        {
            if (continuation is not null) throw new NativeFailure(ErrorCode.InvalidInput, "Native query is complete in one snapshot; no cursor is accepted.");
            var items = await authority.Read(ct);
            var selected = ImmutableArray.CreateBuilder<WorkItem>();
            foreach (var item in items)
            {
                var matches = Model.Matches(query, item);
                if (!matches.IsSuccess) throw new NativeFailure(matches.Error.Code, matches.Error.Message);
                if (matches.Value) selected.Add(item);
            }
            return new QueryPage(selected.ToImmutable(), [], null, true);
        });

    public Task<Result<QueryPage>> ReadAsync(Connection connection, ImmutableArray<ItemKey> keys, CancellationToken ct, bool captureOnly = false)
        => Guard(connection, async () =>
        {
            if (keys.Any(key => !key.BelongsTo(Connection)))
                throw new NativeFailure(ErrorCode.InvalidInput, "Native reads require exact published source identities; seeds are not authoritative items.");
            var items = await authority.Read(ct);
            var selected = items.Where(item => keys.Contains(item.Key)).ToImmutableArray();
            var missing = keys.Except(selected.Select(item => item.Key)).ToArray();
            if (missing.Length != 0)
                throw new NativeFailure(new Error(ErrorCode.NotFound, "An exact native item is absent from this authority.")
                    { Evidence = missing.SelectMany(key => new[] { $"item-unavailable:{key.NativeId}", $"authority-absent:{key.NativeId}" }).ToImmutableArray() });
            return new QueryPage(selected, [], null, true);
        });

    public Task<Result<long>> ImportAsync(Plan plan, CancellationToken ct = default)
        => Guard(plan.Connection, async () =>
        {
            var before = await Snapshot(ct);
            var acquired = Mirror(before, await authority.Read(ct));
            Check(Model.Validate(plan, Schema(), acquired, Capabilities));
            foreach (var op in plan.Operations) Shape(op);
            if (LocalCommit.ReviewedScalar(plan))
            {
                var admitted = await LocalCommit.AdmitScalarAsync(store, plan, before, acquired, null, s => Fence(plan, s), ct);
                return admitted.IsSuccess ? admitted.Value : throw new NativeFailure(admitted.Error);
            }
            Fence(plan, before);
            if (before.Plans.Any(value => value.Digest == plan.Digest))
                throw new NativeFailure(ErrorCode.Conflict, "Retained intent cannot be reset.");
            return await Commit(before, Copy(acquired, before.Version + 1,
                plans: before.Plans.Add(plan),
                journal: before.Journal.AddRange(plan.Operations.Select((_, n) => JournalEntry.Planned(plan.Digest, n)))), ct);
        });

    public Task<Result<Receipt>> ApplyAsync(Plan plan, int operation, Guid attempt, CancellationToken ct)
        => ((IOriginalUpdateProvider)this).ApplyOriginalAsync(plan, operation, attempt, null, ct);

    Task<Result<Receipt>> IOriginalUpdateProvider.ApplyOriginalAsync(Plan plan, int operation, Guid attempt, IOriginalUpdateBarrier? barrier, CancellationToken ct)
        => Guard(plan.Connection, async () =>
        {
            if (attempt == Guid.Empty) throw new NativeFailure(ErrorCode.InvalidInput, "The first attempt needs its durable UUID.");
            var before = await Snapshot(ct);
            var acquired = Mirror(before, await authority.Read(ct));
            Check(Model.ValidateEffect(plan, operation, Schema(), acquired, Capabilities));
            var op = plan.Operations[operation];
            Shape(op);
            Fence(plan, before);
            var began = before.Journal.Single(row => row.Digest == plan.Digest && row.Operation == operation).Begin(attempt);
            if (!began.IsSuccess) throw new NativeFailure(began.Error.Code, began.Error.Message);
            if (LocalCommit.ReviewedScalar(plan))
            {
                var admitted = await LocalCommit.AdmitScalarAsync(store, plan, before, acquired, attempt, s => Fence(plan, s), ct);
                if (!admitted.IsSuccess) throw new NativeFailure(admitted.Error);
            }
            else await Commit(before, Copy(acquired, before.Version + 1, journal: Replace(before.Journal, began.Value)), ct);
            if (barrier is not null)
                await barrier.OpenAsync(plan, attempt, new("authority-update", Connection.Destination, plan.Digest, Connection.IdentityRef,
                    Connection.ResourceScope), ct);
            Receipt receipt;
            try { receipt = await authority.Execute(plan, operation, attempt, ct); }
            catch (NativeRevisionConflict ex)
            {
                receipt = new(plan.Digest, operation, attempt, OpStatus.Failed, ["authority:RevisionRejected"], error: ex.Error);
            }
            catch (Exception ex) when (ex is NativeFailure or Microsoft.Data.Sqlite.SqliteException or IOException or OperationCanceledException)
            {
                // A failed commit acknowledgement is not proof of no effect. Recovery reads the authority ledger.
                receipt = new(plan.Digest, operation, attempt, OpStatus.Indeterminate,
                    [$"Native effect acknowledgement unavailable ({ex.GetType().Name}); original Applying fence retained."],
                    error: new(ErrorCode.Indeterminate, "Observe the original attempt; no replay."));
                return receipt;
            }
            return await Persist(plan, receipt, null);
        });

    public Task<Result<Receipt>> VerifyAsync(Plan plan, Receipt acknowledgement, CancellationToken ct)
        => Guard(plan.Connection, async () =>
        {
            var before = await Snapshot(ct);
            var row = Row(before, plan, acknowledgement.Operation);
            var rechecking = row.CanRecheckAcknowledgedCreate && plan.Operations[acknowledgement.Operation].Kind == OpKind.Create;
            if (!rechecking && (row.Status != OpStatus.Applied || row.Receipts.Length != 1) || row.Attempt != acknowledgement.Attempt
                || !Same(row.Receipts[0], acknowledgement))
                throw new NativeFailure(ErrorCode.Conflict, "Verification requires the exact durable Applied acknowledgement.");
            var authoritative = await authority.Recover(plan, acknowledgement.Operation, acknowledgement.Attempt, ct);
            if (authoritative is null || !Same(authoritative, acknowledgement))
                throw new NativeFailure(ErrorCode.Conflict, "The original attributable native effect is unavailable.");
            var items = await authority.Read(ct);
            var op = plan.Operations[acknowledgement.Operation];
            var observed = items.SingleOrDefault(item => item.Key == (acknowledgement.PublishedKey ?? op.Item));
            var matches = plan.SchemaFingerprint == Schema().Fingerprint && observed is not null
                && observed.Revision == acknowledgement.Revision
                && op.Fields.All(field => observed.Fields.TryGetValue(field.Key, out var value) && value.Equals(field.Value));
            var receipt = new Receipt(plan.Digest, acknowledgement.Operation, acknowledgement.Attempt,
                matches ? OpStatus.Verified : OpStatus.Partial,
                [$"source:{Connection.ResourceScope}", $"principal:{Connection.IdentityRef}", "Separate authoritative readback; no replay."],
                observed?.Revision, acknowledgement.PublishedKey,
                matches ? null : new(ErrorCode.Partial, "The exact native effect is no longer fully observed."));
            return rechecking && !matches ? row.Receipts[^1] : await Persist(plan, receipt, items);
        });

    Task<Result<Receipt>> IOriginalUpdateProvider.VerifyOriginalAsync(Plan plan, Receipt acknowledgement, CancellationToken ct)
        => VerifyAsync(plan, acknowledgement, ct);

    async Task<Result<bool>> IOriginalUpdateProvider.CheckClosedAsync(Plan plan, Guid attempt, CancellationToken ct)
    {
        var settled = await authority.SettleOriginalUpdateAsync(plan, attempt, ct);
        return settled.IsSuccess ? Result<bool>.Ok(settled.Value.Status == OpStatus.Failed) : Result<bool>.Fail(settled.Error);
    }

    Task<Result<Receipt>> IOriginalUpdateProvider.InspectOriginalAsync(Plan plan, Guid attempt, OriginalDispatch? request, CancellationToken ct)
        => Guard(plan.Connection, async () =>
        {
            var row = Row(await Snapshot(ct), plan, 0);
            if (row.Attempt != attempt || request is not null && request != new OriginalDispatch("authority-update", Connection.Destination,
                plan.Digest, Connection.IdentityRef, Connection.ResourceScope))
                throw new NativeFailure(ErrorCode.Conflict, "Expected the original authority attempt, not a transport receipt.");
            if (row.Status != OpStatus.Applying && plan.Operations[0].Kind != OpKind.Create) return row.Receipts[^1];
            var settled = await authority.SettleOriginalUpdateAsync(plan, attempt, ct);
            if (!settled.IsSuccess) throw new NativeFailure(settled.Error);
            if (row.Status == OpStatus.Applying) return await Persist(plan, settled.Value, null);
            if (!Same(row.Receipts[0], settled.Value)) throw new NativeFailure(ErrorCode.Conflict, "Contradictory original native creation proof.");
            return row.Receipts[^1];
        });

    Task<Result<Receipt>> IOriginalUpdateProvider.ObserveDispatchedFieldEditAsync(
        Plan plan, Guid attempt, OriginalDispatch request, CancellationToken ct)
        => ObserveDispatchedAsync(plan, attempt, request, OpKind.Batch, ct);

    Task<Result<Receipt>> IOriginalUpdateProvider.ObserveDispatchedCreateAsync(
        Plan plan, Guid attempt, OriginalDispatch request, CancellationToken ct)
        => ObserveDispatchedAsync(plan, attempt, request, OpKind.Create, ct);

    private Task<Result<Receipt>> ObserveDispatchedAsync(
        Plan plan, Guid attempt, OriginalDispatch request, OpKind kind, CancellationToken ct)
        => Guard(plan.Connection, async () =>
        {
            var row = Row(await Snapshot(ct), plan, 0);
            if (row.Attempt != attempt || plan.Operations is not [var operation] || operation.Kind != kind
                || request != new OriginalDispatch("authority-update", Connection.Destination,
                    plan.Digest, Connection.IdentityRef, Connection.ResourceScope))
                throw new NativeFailure(ErrorCode.Conflict, "The original native effect could not be correlated.");
            if (row.Status != OpStatus.Applying && kind != OpKind.Create) return row.Receipts[^1];
            var original = await authority.Recover(plan, 0, attempt, ct);
            if (original is null)
                throw new NativeFailure(ErrorCode.Indeterminate, "No attributable authority receipt was found; no replay.");
            if (row.Status == OpStatus.Applying) return await Persist(plan, original, null);
            if (row.Receipts.IsEmpty || !Same(row.Receipts[0], original))
                throw new NativeFailure(ErrorCode.Conflict, "Contradictory original native creation proof.");
            return row.Receipts[^1];
        });

    public Task<Result<Receipt>> RecoverAsync(Plan plan, int operation, CancellationToken ct = default)
        => Guard(plan.Connection, async () =>
        {
            var before = await Snapshot(ct);
            var row = Row(before, plan, operation);
            if (row.Status == OpStatus.Applied)
            {
                var verified = await VerifyAsync(plan, row.Receipts[0], ct);
                if (!verified.IsSuccess) throw new NativeFailure(verified.Error.Code, verified.Error.Message);
                return verified.Value;
            }
            if (row.Status == OpStatus.Applying)
            {
                var original = await authority.Recover(plan, operation, row.Attempt, ct);
                return await Persist(plan, original ?? new(plan.Digest, operation, row.Attempt, OpStatus.Indeterminate,
                    ["No attributable authority receipt for the original Applying attempt; no replay."],
                    error: new(ErrorCode.Indeterminate, "Original attempt remains protected.")), null);
            }
            return row.Receipts.IsEmpty ? throw new NativeFailure(ErrorCode.Conflict, "Unattempted intent is not recovery.") : row.Receipts[^1];
        });

    private async Task<Receipt> Persist(Plan plan, Receipt receipt, ImmutableArray<WorkItem>? observations)
    {
        var key = receipt.PublishedKey ?? plan.Operations[receipt.Operation].Item;
        var result = await LocalCommit.ReceiptAsync(store, plan, receipt, before => observations is { } items
            ? Copy(before, before.Version, items: before.Items.Where(i => i.Key != key).Concat(items.Where(i => i.Key == key))) : before);
        if (!result.IsSuccess) throw new NativeFailure(result.Error);
        return receipt;
    }

    private static void Shape(Op op)
    {
        if (op.Kind is not (OpKind.Create or OpKind.Batch) || op.Type is not (null or ItemType)
            || op.Body is not null || op.Other is not null || op.Relation is not null || op.Resource is not null || !op.Links.IsEmpty
            || op.Fields.Any(field => field.Key switch
            {
                Title or StateField => field.Value.Kind != FieldKind.Text || string.IsNullOrWhiteSpace(field.Value.Text),
                Description => field.Value.Kind != FieldKind.Markdown,
                _ => true
            }))
            throw new NativeFailure(ErrorCode.Unsupported, "Native items support schema-qualified scalar creation and atomic edits only.");
    }

    private static void Fence(Plan plan, StoreSnapshot before)
    {
        foreach (var row in before.Journal.Where(row => row.Status is OpStatus.Applying or OpStatus.Applied or OpStatus.Indeterminate or OpStatus.Partial))
        {
            var previous = before.Plans.Single(value => value.Digest == row.Digest).Operations[row.Operation];
            var target = before.Mappings.SingleOrDefault(mapping => mapping.Local == previous.Item)?.Remote ?? previous.Item;
            if (plan.Operations.Any(op => op.Item == previous.Item || op.Item == target))
                throw new NativeFailure(ErrorCode.Indeterminate, "An unresolved original operation fences this target across replacement digests.");
        }
    }

    private static JournalEntry Row(StoreSnapshot before, Plan plan, int operation)
        => operation >= 0 && operation < plan.Operations.Length
            && before.Plans.Any(value => value.Digest == plan.Digest)
            && before.Journal.SingleOrDefault(row => row.Digest == plan.Digest && row.Operation == operation) is { } found
                ? found : throw new NativeFailure(ErrorCode.Conflict, "The exact retained plan and ordinal are required.");
    private Task<Result<T>> Guard<T>(Connection connection, Func<Task<T>> action)
        => NativeGuard.Run(async () =>
        {
            if (connection != Connection) throw new NativeFailure(ErrorCode.Conflict, "Exact native source, destination and principal binding required.");
            return await action();
        });
    private async Task<StoreSnapshot> Snapshot(CancellationToken ct)
    {
        var read = await store.ReadAsync(Connection, ct);
        return read.IsSuccess ? read.Value : throw new NativeFailure(read.Error.Code, read.Error.Message);
    }
    private async Task<long> Commit(StoreSnapshot before, StoreSnapshot next, CancellationToken ct)
    {
        var committed = await store.CommitAsync(Connection, before.Version, next, ct);
        return committed.IsSuccess ? committed.Value : throw new NativeFailure(committed.Error.Code, committed.Error.Message);
    }
    private static void Check(ImmutableArray<Error> errors)
    {
        if (!errors.IsEmpty) throw new NativeFailure(errors[0].Code, string.Join("; ", errors.Select(error => error.Message)));
    }
    private static bool Same(Receipt left, Receipt right) => left.Digest == right.Digest && left.Operation == right.Operation
        && left.Attempt == right.Attempt && left.Status == right.Status && left.PublishedKey == right.PublishedKey
        && left.Revision == right.Revision && left.Evidence.SequenceEqual(right.Evidence) && left.Error == right.Error;
    private static IEnumerable<JournalEntry> Replace(ImmutableArray<JournalEntry> journal, JournalEntry entry)
        => journal.Select(row => row.Digest == entry.Digest && row.Operation == entry.Operation ? entry : row);
    private static StoreSnapshot Mirror(StoreSnapshot before, ImmutableArray<WorkItem> observations)
        => Copy(before, before.Version, items: observations);
    private static StoreSnapshot Copy(StoreSnapshot before, long version, IEnumerable<WorkItem>? items = null,
        IEnumerable<Plan>? plans = null, IEnumerable<JournalEntry>? journal = null, IEnumerable<PublishMapping>? mappings = null)
        => new(version, items ?? before.Items, before.Relationships, before.RetainedItems, plans ?? before.Plans,
            journal ?? before.Journal, mappings ?? before.Mappings, before.Benches);
}
