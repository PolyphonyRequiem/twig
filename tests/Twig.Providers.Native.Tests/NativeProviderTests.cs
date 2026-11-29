using Microsoft.Data.Sqlite;
using Shouldly;
using Twig.Core;
using Twig.Providers.Native;
using Twig.Store.Sqlite;
using Xunit;

namespace Twig.Providers.Native.Tests;

public sealed class NativeProviderTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "twig-native-" + Guid.NewGuid().ToString("N"));
    public NativeProviderTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task WorkspaceMirrorCannotBeOpenedAsTwigProviderAuthority()
    {
        var path = Path.Combine(root, "mirror.db");
        (await SqliteStore.CreateAsync(path)).IsSuccess.ShouldBeTrue();
        var result = await NativeAuthority.OpenAsync(path);
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(ErrorCode.Conflict);
        result.Error.Message.ShouldContain("Not an authority database for the Twig provider");
    }

    [Fact]
    public async Task ActualSqliteHandleRejectsACopyEvenWhenTheAdmittedPathAgainNamesTheOriginal()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(root, "authority.db");
        (await NativeAuthority.CreateAsync(path)).IsSuccess.ShouldBeTrue();
        using var admitted = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var identity = NativeAuthority.ReadFileIdentity(admitted);
        var copied = Path.Combine(root, "copy.db");
        File.Copy(path, copied);
        // A live connection to the copy and a current pathname for the original are the two
        // observations a path ABA would leave. Cloning the bytes preserves the logical source ID.
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = copied, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        NativeAuthority.ReadFileIdentity(current).ShouldBe(identity);

        var mismatch = Should.Throw<NativeFailure>(() => NativeAuthority.RequireActualBenchFile(db, identity));
        mismatch.Error.Code.ShouldBe(ErrorCode.Conflict);
    }

    [Fact]
    public async Task Published_identity_is_authoritative_across_restart_not_a_draft_or_mirror()
    {
        var (authority, mirror, provider) = await Open();
        var (plan, seed) = await Seed(provider, mirror);
        (await provider.ImportAsync(plan, default)).IsSuccess.ShouldBeTrue();
        var applied = (await provider.ApplyAsync(plan, 0, Guid.NewGuid(), default)).Value;
        applied.Status.ShouldBe(OpStatus.Applied);
        applied.PublishedKey!.IsLocal.ShouldBeFalse();
        applied.PublishedKey.Provider!.Value.ShouldBe("twig");
        applied.PublishedKey.ShouldNotBe(seed);
        var verified = (await provider.VerifyAsync(plan, applied, default)).Value;
        verified.Status.ShouldBe(OpStatus.Verified);
        var reopened = (await NativeAuthority.OpenAsync(Path.Combine(root, "authority.db"))).Value;
        reopened.Connection.ShouldBe(authority.Connection);
        var emptyMirror = (await SqliteStore.CreateAsync(Path.Combine(root, "other-mirror.db"))).Value;
        var restarted = new NativeProvider(reopened, emptyMirror);
        var read = (await restarted.ReadAsync(reopened.Connection, [applied.PublishedKey], default)).Value;
        read.Items.Single().Fields[NativeProvider.Title].Text.ShouldBe("A durable item");
        (await emptyMirror.ReadAsync(reopened.Connection, default)).Value.Items.ShouldBeEmpty();
        (await restarted.ReadAsync(reopened.Connection, [seed], default)).IsSuccess.ShouldBeFalse();
        (await provider.ApplyAsync(plan, 0, Guid.NewGuid(), default)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task Wrong_digest_binding_and_revision_never_write()
    {
        var (authority, mirror, provider) = await Open();
        var (plan, _) = await Seed(provider, mirror);
        var wrong = authority.Connection with { };
        wrong = new(wrong.Provider, wrong.ResourceScope, "another-destination", wrong.IdentityRef);
        (await provider.ReadAsync(wrong, [], default)).IsSuccess.ShouldBeFalse();
        (await provider.ImportAsync(plan, default)).IsSuccess.ShouldBeTrue();
        var applied = (await provider.ApplyAsync(plan, 0, Guid.NewGuid(), default)).Value;
        (await provider.VerifyAsync(plan, applied, default)).Value.Status.ShouldBe(OpStatus.Verified);
        var original = (await provider.ReadAsync(authority.Connection, [applied.PublishedKey!], default)).Value.Items.Single();
        var before = (await mirror.ReadAsync(authority.Connection, default)).Value;
        var changes = FieldValues.Empty.Set(NativeProvider.Title, FieldValue.String("Changed"));
        var edit = new Plan(authority.Connection, plan.SchemaFingerprint, before.Version,
            [new("edit", OpKind.Batch, original.Key, original.Revision, changes)]);
        (await provider.ImportAsync(edit, default)).IsSuccess.ShouldBeTrue();
        var ack = (await provider.ApplyAsync(edit, 0, Guid.NewGuid(), default)).Value;
        (await provider.VerifyAsync(edit, ack, default)).Value.Status.ShouldBe(OpStatus.Verified);
        before = (await mirror.ReadAsync(authority.Connection, default)).Value;
        var stale = new Plan(authority.Connection, plan.SchemaFingerprint, before.Version,
            [new("stale", OpKind.Batch, original.Key, original.Revision, changes)]);
        (await provider.ImportAsync(stale, default)).IsSuccess.ShouldBeFalse();
        (await provider.ReadAsync(authority.Connection, [original.Key], default)).Value.Items.Single()
            .Fields[NativeProvider.Title].Text.ShouldBe("Changed");
    }

    [Fact]
    public async Task Interrupted_fence_without_authority_receipt_is_not_replayed()
    {
        var (_, mirror, provider) = await Open();
        var (plan, _) = await Seed(provider, mirror);
        (await provider.ImportAsync(plan, default)).IsSuccess.ShouldBeTrue();
        var before = (await mirror.ReadAsync(plan.Connection, default)).Value;
        var attempt = Guid.NewGuid();
        var began = before.Journal.Single().Begin(attempt).Value;
        var next = new StoreSnapshot(before.Version + 1, before.Items, before.Relationships, before.RetainedItems,
            before.Plans, [began], before.Mappings, before.Benches);
        (await mirror.CommitAsync(plan.Connection, before.Version, next, default)).IsSuccess.ShouldBeTrue();
        (await provider.RecoverAsync(plan, 0, default)).Value.Status.ShouldBe(OpStatus.Indeterminate);
        (await provider.ApplyAsync(plan, 0, attempt, default)).IsSuccess.ShouldBeFalse();
        before = (await mirror.ReadAsync(plan.Connection, default)).Value;
        var replacement = new Plan(plan.Connection, plan.SchemaFingerprint, before.Version,
            [new("replacement-digest", OpKind.Create, plan.Operations[0].Item, fields: plan.Operations[0].Fields,
                type: NativeProvider.ItemType, concurrency: ConcurrencyMode.ObservedNonAtomic)]);
        replacement.Digest.ShouldNotBe(plan.Digest);
        (await provider.ImportAsync(replacement)).Error.Code.ShouldBe(ErrorCode.Conflict);
        (await mirror.ReadAsync(plan.Connection, default)).Value.Journal.Single().Digest.ShouldBe(plan.Digest);
        var page = await provider.QueryAsync(plan.Connection, new(QueryKind.All), null, default);
        page.Value.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Replaced_authority_and_wrong_principal_never_adopt_old_bindings()
    {
        var (authority, mirror, provider) = await Open();
        var (plan, _) = await Seed(provider, mirror);
        (await provider.ImportAsync(plan)).IsSuccess.ShouldBeTrue();
        var wrongOwner = new Connection(authority.Connection.Provider, authority.Connection.ResourceScope,
            authority.Connection.Destination, "another-principal");
        (await provider.DiscoverSchemaAsync(wrongOwner, default)).IsSuccess.ShouldBeFalse();
        var replacementPath = Path.Combine(root, "replacement.db");
        var replacement = (await NativeAuthority.CreateAsync(replacementPath)).Value;
        replacement.Connection.ShouldNotBe(authority.Connection);
        File.Move(replacementPath, authority.DatabasePath, overwrite: true);
        (await provider.ApplyAsync(plan, 0, Guid.NewGuid(), default)).Error.Code.ShouldBe(ErrorCode.Conflict);
        var observed = new NativeProvider((await NativeAuthority.OpenAsync(authority.DatabasePath)).Value, mirror);
        (await observed.QueryAsync(observed.Connection, new(QueryKind.All), null, default)).Value.Items.ShouldBeEmpty();
        (await mirror.ReadAsync(authority.Connection, default)).Value.Journal.Single().Status.ShouldBe(OpStatus.Planned);
    }

    private async Task<(NativeAuthority, SqliteStore, NativeProvider)> Open()
    {
        var authority = (await NativeAuthority.CreateAsync(Path.Combine(root, "authority.db"))).Value;
        var mirror = (await SqliteStore.CreateAsync(Path.Combine(root, "mirror.db"))).Value;
        return (authority, mirror, new NativeProvider(authority, mirror));
    }

    [Fact]
    public async Task Original_update_settlement_prevents_late_execution_after_owner_exit()
    {
        var (authority, mirror, provider) = await Open();
        var (seed, _) = await Seed(provider, mirror);
        (await provider.ImportAsync(seed)).IsSuccess.ShouldBeTrue();
        var created = (await provider.ApplyAsync(seed, 0, Guid.NewGuid(), default)).Value;
        (await provider.VerifyAsync(seed, created, default)).Value.Status.ShouldBe(OpStatus.Verified);
        var before = (await mirror.ReadAsync(authority.Connection, default)).Value;
        var item = before.Items.Single();
        var plan = new Plan(authority.Connection, seed.SchemaFingerprint, before.Version,
            [new("update", OpKind.Batch, item.Key, item.Revision,
                FieldValues.Empty.Set(NativeProvider.Title, FieldValue.String("late")))]);
        var attempt = Guid.NewGuid();
        var reopened = (await NativeAuthority.OpenAsync(authority.DatabasePath)).Value;
        var rejected = (await reopened.SettleOriginalUpdateAsync(plan, attempt, default)).Value;
        rejected.Status.ShouldBe(OpStatus.Failed);
        rejected.Evidence.ShouldContain("authority:RejectedNoEffect");
        (await provider.ImportAsync(plan)).IsSuccess.ShouldBeTrue();
        (await provider.ApplyAsync(plan, 0, attempt, default)).Value.Status.ShouldBe(OpStatus.Failed);
        (await provider.ReadAsync(authority.Connection, [item.Key], default)).Value.Items.Single().Revision.ShouldBe(item.Revision);
    }

    [Fact]
    public async Task Authority_commit_survives_lost_client_ack_and_recovers_only_original_effect()
    {
        var (authority, mirror, provider) = await Open();
        var (plan, seed) = await Seed(provider, mirror);
        (await provider.ImportAsync(plan)).IsSuccess.ShouldBeTrue();
        var attempt = Guid.NewGuid();
        var interrupted = new NativeProvider(authority, new RejectAppliedStore(mirror));
        (await interrupted.ApplyAsync(plan, 0, attempt, default)).IsSuccess.ShouldBeFalse();
        (await mirror.ReadAsync(authority.Connection, default)).Value.Journal.Single().Status.ShouldBe(OpStatus.Applying);
        var reopened = (await NativeAuthority.OpenAsync(authority.DatabasePath)).Value;
        var restarted = new NativeProvider(reopened, mirror);
        var receipt = (await restarted.RecoverAsync(plan, 0)).Value;
        receipt.Status.ShouldBe(OpStatus.Applied);
        receipt.Attempt.ShouldBe(attempt);
        (await restarted.VerifyAsync(plan, receipt, default)).Value.Status.ShouldBe(OpStatus.Verified);
        var snapshot = (await mirror.ReadAsync(authority.Connection, default)).Value;
        snapshot.Mappings.Single().Local.ShouldBe(seed);
        snapshot.Mappings.Single().Remote.ShouldBe(receipt.PublishedKey);
        (await restarted.ApplyAsync(plan, 0, Guid.NewGuid(), default)).IsSuccess.ShouldBeFalse();
        (await restarted.QueryAsync(authority.Connection, new(QueryKind.All), null, default)).Value.Items.Length.ShouldBe(1);
        (await NativeAuthority.OpenAsync(mirror.DatabasePath)).IsSuccess.ShouldBeFalse();
    }

    private sealed class RejectAppliedStore(IStore inner) : IStore
    {
        public Task<Result<StoreSnapshot>> ReadAsync(Connection connection, CancellationToken ct) => inner.ReadAsync(connection, ct);
        public Task<Result<long>> CommitAsync(Connection connection, long expectedVersion, StoreSnapshot next, CancellationToken ct)
            => next.Journal.Any(entry => entry.Status == OpStatus.Applied)
                ? Task.FromResult(Result<long>.Fail(ErrorCode.StorageUnavailable, "Simulated lost client acknowledgement."))
                : inner.CommitAsync(connection, expectedVersion, next, ct);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Receipt_reduces_onto_disjoint_commits_or_yields_after_three_local_attempts(int losses)
    {
        var (authority, mirror, provider) = await Open();
        var (plan, _) = await Seed(provider, mirror);
        (await provider.ImportAsync(plan)).IsSuccess.ShouldBeTrue();
        var racing = new RaceAppliedStore(mirror, losses);
        var attempt = Guid.NewGuid();
        var applied = await new NativeProvider(authority, racing).ApplyAsync(plan, 0, attempt, default);
        racing.LocalAttempts.ShouldBe(3);
        applied.IsSuccess.ShouldBe(losses < 3);
        var recovered = (await provider.RecoverAsync(plan, 0)).Value;
        recovered.Attempt.ShouldBe(attempt);
        (await mirror.ReadAsync(plan.Connection, default)).Value.RetainedItems.Length.ShouldBe(1 + losses);
        (await provider.QueryAsync(plan.Connection, new(QueryKind.All), null, default)).Value.Items.Length.ShouldBe(1);
    }

    [Theory]
    [InlineData(OpStatus.Planned)]
    [InlineData(OpStatus.Applying)]
    public async Task Reviewed_update_admission_reduces_disjoint_versions_without_reacquiring_or_losing_intent(OpStatus stage)
    {
        var (authority, mirror, provider) = await Open();
        var (seed, _) = await Seed(provider, mirror);
        (await provider.ImportAsync(seed)).IsSuccess.ShouldBeTrue();
        var created = (await provider.ApplyAsync(seed, 0, Guid.NewGuid(), default)).Value;
        (await provider.VerifyAsync(seed, created, default)).Value.Status.ShouldBe(OpStatus.Verified);
        var item = (await mirror.ReadAsync(authority.Connection, default)).Value.Items.Single();
        var plan = new Plan(authority.Connection, seed.SchemaFingerprint, 0, [new("update", OpKind.Batch, item.Key, item.Revision,
            FieldValues.Empty.Set(NativeProvider.Title, FieldValue.String("new")))], review: new(Guid.NewGuid(), mirror.InstanceId, authority.Connection.IdentityRef, "no-draft"));
        var racing = new RaceAppliedStore(mirror, 2, stage);
        var writer = new NativeProvider(authority, racing);
        (await writer.ImportAsync(plan)).IsSuccess.ShouldBeTrue();
        var attempt = Guid.NewGuid();
        var receipt = (await writer.ApplyAsync(plan, 0, attempt, default)).Value;
        receipt.Attempt.ShouldBe(attempt);
        receipt.Status.ShouldBe(OpStatus.Applied);
        (await mirror.ReadAsync(authority.Connection, default)).Value.RetainedItems.Length.ShouldBe(3);
    }

    private sealed class RaceAppliedStore(IStore inner, int losses, OpStatus stage = OpStatus.Applied) : IStore
    {
        public int LocalAttempts { get; private set; }
        public Task<Result<StoreSnapshot>> ReadAsync(Connection connection, CancellationToken ct) => inner.ReadAsync(connection, ct);
        public async Task<Result<long>> CommitAsync(Connection connection, long expectedVersion, StoreSnapshot next, CancellationToken ct)
        {
            if (next.Journal.Any(entry => entry.Status == stage) && ++LocalAttempts <= losses)
            {
                var s = (await inner.ReadAsync(connection, ct)).Value;
                var other = new Seed(ItemKey.Local(Guid.NewGuid()), NativeProvider.ItemType, FieldValues.Empty);
                (await inner.CommitAsync(connection, s.Version, new(s.Version + 1, s.Items, s.Relationships,
                    s.RetainedItems.Add(other), s.Plans, s.Journal, s.Mappings, s.Benches), ct)).IsSuccess.ShouldBeTrue();
            }
            return await inner.CommitAsync(connection, expectedVersion, next, ct);
        }
    }

    private static async Task<(Plan, ItemKey)> Seed(NativeProvider provider, SqliteStore mirror)
    {
        var key = ItemKey.Local(Guid.NewGuid());
        var fields = FieldValues.Empty.Set(NativeProvider.Title, FieldValue.String("A durable item"))
            .Set(NativeProvider.Description, FieldValue.RichText("Details", FieldKind.Markdown))
            .Set(NativeProvider.StateField, FieldValue.String("Open"));
        var connection = provider.Connection;
        (await mirror.CommitAsync(connection, 0, new(1, retainedItems: [new Seed(key, NativeProvider.ItemType, fields)]), default))
            .IsSuccess.ShouldBeTrue();
        var schema = (await provider.DiscoverSchemaAsync(connection, default)).Value;
        return (new(connection, schema.Fingerprint, 1,
            [new("create", OpKind.Create, key, fields: fields, type: NativeProvider.ItemType,
                concurrency: ConcurrencyMode.ObservedNonAtomic)]), key);
    }
}
