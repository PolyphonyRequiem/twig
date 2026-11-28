using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Twig.Core;
using Twig.Infrastructure.Policy;
using Twig.Infrastructure.Services;
using Twig.Providers.Native;
using Twig.Store.Sqlite;
using Xunit;

namespace Twig.Server.Tests;

public sealed class ReviewedFieldEditTests
{
    [Theory]
    [InlineData("description", "acknowledged", "reviewed")]
    [InlineData("title", "review-required", "competing")]
    [InlineData("state", "review-required", "original")]
    public async Task OnlyReviewedAndValidationValuesMustRemainCurrent(string drift, string original, string title)
    {
        await using var fixture = await EditFixture.OpenAsync();
        var review = await fixture.Prepare();
        review.Outcome.ShouldBe("prepared");
        review.Review.ShouldNotBeNull().Reviewed[NativeProvider.Title].Value.GetString().ShouldBe("original");
        review.Review.Concurrency.ShouldBe("atomic-revision-guard");
        (await fixture.ReadItem()).Fields[NativeProvider.Title].Text.ShouldBe("original");
        await fixture.CompetingEdit(drift switch
        {
            "description" => FieldValues.Empty.Set(NativeProvider.Description, FieldValue.RichText("changed description", FieldKind.Markdown)),
            "title" => EditFixture.Title("competing"),
            "state" => FieldValues.Empty.Set(NativeProvider.StateField, FieldValue.String("Active")),
            _ => throw new ArgumentOutOfRangeException(nameof(drift)),
        });
        var handle = review.Handle.ShouldNotBeNull();
        (await fixture.Send("submit", handle)).Outcome.ShouldBe("admitted");
        await fixture.Drain();
        (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull().Original.ShouldBe(original);
        (await fixture.ReadItem()).Fields[NativeProvider.Title].Text.ShouldBe(title);
        if (drift == "description")
            (await fixture.ReadItem()).Fields[NativeProvider.Description].Text.ShouldBe("changed description");
    }

    [Fact]
    public async Task RevisionGuardRefusesChangeAfterProviderValidation()
    {
        await using var fixture = await EditFixture.OpenAsync();
        var handle = (await fixture.Prepare()).Handle.ShouldNotBeNull();
        fixture.Mirror.BeforeEffect = () => fixture.CompetingEdit(EditFixture.Title("won the race"));
        (await fixture.Send("submit", handle)).Outcome.ShouldBe("admitted");
        await fixture.Drain();
        var item = await fixture.ReadItem();
        item.Fields[NativeProvider.Title].Text.ShouldBe("won the race");
        var observed = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        observed.Original.ShouldBe("review-required");
        observed.Readback.ShouldBe("different");
        (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull().Original.ShouldBe("review-required");
        (await fixture.ReadItem()).Revision.ShouldBe(item.Revision);
    }

    [Fact]
    public async Task DisconnectAfterAdmissionAndBenchLossDoNotStrandOrReplayTheOriginal()
    {
        await using var fixture = await EditFixture.OpenAsync();
        var bench = (await fixture.Benches.SaveAsync(new(Guid.NewGuid(), "Origin", []), 0)).Value;
        var handle = (await fixture.Prepare()).Handle.ShouldNotBeNull();
        (await fixture.Benches.DeleteAsync(bench.Id, bench.Revision)).Value.ShouldBeTrue();
        fixture.ParkWorker();
        await fixture.SendAndDisconnectAfterAdmission(handle);
        (await fixture.ReadItem()).Fields[NativeProvider.Title].Text.ShouldBe("original");
        fixture.ReleaseWorker();
        await fixture.Drain();
        var applied = await fixture.ReadItem();
        applied.Fields[NativeProvider.Title].Text.ShouldBe("reviewed");

        fixture.Denied = true;
        var denied = await fixture.Send("observe", handle);
        denied.Outcome.ShouldBe("denied");
        denied.Observation.ShouldBeNull();
        denied.Handle.ShouldBeNull();
        (await fixture.Send("submit", handle)).Outcome.ShouldBe("denied");
        fixture.Denied = false;

        await fixture.RestartOwner();
        var observation = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        observation.Original.ShouldBe("acknowledged");
        observation.Readback.ShouldBe("confirmed");
        observation.Settlement.ShouldBe("no-local-revision");
        (await fixture.Send("submit", handle)).Outcome.ShouldBe("already-admitted");
        (await fixture.ReadItem()).Revision.ShouldBe(applied.Revision);
        fixture.Mirror.Attempts.ShouldBe(1);
    }

    [Theory]
    [InlineData(false, "confirmed", "settled")]
    [InlineData(true, "different", "not-settled")]
    public async Task LostAcknowledgementRequiresTheWholeRequestedEditToSettle(bool partial, string readback, string settlement)
    {
        await using var fixture = await EditFixture.OpenAsync();
        var changes = EditFixture.Title("reviewed").Set(NativeProvider.Description, FieldValue.RichText("reviewed description", FieldKind.Markdown));
        var draft = await fixture.RetainEdit(changes);
        var review = await fixture.Prepare(changes);
        review.Review.ShouldNotBeNull().LocalRevision.ShouldBe(draft.CaptureRevision);
        var handle = review.Handle.ShouldNotBeNull();
        fixture.Mirror.WithholdAcknowledgement = true;
        (await fixture.Send("submit", handle)).Outcome.ShouldBe("admitted");
        await fixture.Drain();
        if (partial)
            await fixture.CompetingEdit(FieldValues.Empty.Set(NativeProvider.Description, FieldValue.RichText("not reviewed", FieldKind.Markdown)));
        var after = await fixture.ReadItem();
        await fixture.RestartOwner();
        var observation = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        observation.Original.ShouldBe("uncertain");
        observation.Readback.ShouldBe(readback);
        observation.Settlement.ShouldBe(settlement);
        if (partial) (await fixture.ReadDraft()).ShouldBe(draft);
        else (await fixture.ReadDraft()).ShouldBeNull();
        (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull().Settlement.ShouldBe(settlement);
        (await fixture.ReadItem()).Revision.ShouldBe(after.Revision);
        fixture.Mirror.Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task ReplacedLocalRevisionBeforeDispatchRequiresAnotherReviewEvenWithIdenticalText()
    {
        await using var fixture = await EditFixture.OpenAsync();
        var old = await fixture.RetainEdit(EditFixture.Title("reviewed"));
        var handle = (await fixture.Prepare()).Handle.ShouldNotBeNull();
        fixture.Mirror.BeforeEffect = async () => await fixture.RetainEdit(EditFixture.Title("reviewed"));
        (await fixture.Send("submit", handle)).Outcome.ShouldBe("admitted");
        await fixture.Drain();
        var observed = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        observed.Original.ShouldBe("review-required");
        observed.Settlement.ShouldBe("not-settled");
        (await fixture.ReadItem()).Fields[NativeProvider.Title].Text.ShouldBe("original");
        (await fixture.ReadDraft()).ShouldNotBeNull().CaptureRevision.ShouldNotBe(old.CaptureRevision);
    }

    [Fact]
    public async Task AnAcknowledgedOriginalDoesNotClearOrRebaseNewerLocalEdits()
    {
        await using var fixture = await EditFixture.OpenAsync();
        var draft = await fixture.RetainEdit(EditFixture.Title("reviewed"));
        var handle = (await fixture.Prepare()).Handle.ShouldNotBeNull();
        LocalEdits? newer = null;
        fixture.Mirror.AfterEffect = async () => newer = await fixture.RetainEdit(EditFixture.Title("newer intention"));
        (await fixture.Send("submit", handle)).Outcome.ShouldBe("admitted");
        await fixture.Drain();
        var result = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        result.Original.ShouldBe("acknowledged");
        result.Readback.ShouldBe("confirmed");
        result.Settlement.ShouldBe("preserved");
        var retained = (await fixture.ReadDraft()).ShouldNotBeNull();
        retained.ShouldBe(newer);
        retained.CaptureRevision.ShouldNotBe(draft.CaptureRevision);
        retained.EditBaseline.Revision.ShouldBe(draft.EditBaseline.Revision);
        retained.EditBaseline.Fields[NativeProvider.Title].Text.ShouldBe("original");
        fixture.Mirror.Attempts.ShouldBe(1);
    }

    private sealed class EditFixture : IAsyncDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), $"twig-reviewed-edit-{Guid.NewGuid():N}");
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        private readonly TaskCompletionSource workerParked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource workerRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private NativeAuthority authority = null!;
        private SqliteStore store = null!;
        private NativeProvider provider = null!;
        private CoreWorkspace workspace = null!;
        private ItemKey key = null!;
        private ReviewedFieldEdits edits = null!;
        private CommandListener listener = null!;
        private string pipeName = "";
        private Guid boot;
        private int acquisitions;
        private int parkAt;
        internal volatile bool Denied;
        internal ControlledMirror Mirror { get; private set; } = null!;
        internal UserBenchStore Benches { get; private set; } = null!;

        internal static FieldValues Title(string value) => FieldValues.Empty.Set(NativeProvider.Title, FieldValue.String(value));

        internal static async Task<EditFixture> OpenAsync()
        {
            var fixture = new EditFixture();
            await fixture.Initialize();
            return fixture;
        }

        private async Task Initialize()
        {
            Directory.CreateDirectory(root);
            authority = Require(await NativeAuthority.CreateAsync(Path.Combine(root, "authority.db"), timeout.Token));
            store = Require(await SqliteStore.CreateAsync(Path.Combine(root, "core.db"), timeout.Token));
            Mirror = new(store);
            provider = new(authority, Mirror);
            workspace = new(provider.Connection, provider, store, new ConfiguredPolicyProjectionSource(root),
                provider.Connection.IdentityRef, root, store.InstanceId);
            var seed = Require(await workspace.StageSeedAsync(NativeProvider.ItemType, Title("original")
                .Set(NativeProvider.StateField, FieldValue.String("Open"))
                .Set(NativeProvider.Description, FieldValue.RichText("original description", FieldKind.Markdown)), timeout.Token));
            var preview = Require(await workspace.PreviewDraftAsync(seed.Key, timeout.Token));
            var created = Require(await workspace.SaveDraftAsync(preview, timeout.Token));
            created.EffectsVerified.ShouldBeTrue(created.Error?.Message);
            key = created.Receipts.Single().PublishedKey.ShouldNotBeNull();
            Mirror.Attempts = 0;
            Benches = new(Path.Combine(root, "benches.db"));
            StartOwner();
        }

        private void StartOwner()
        {
            var stamp = new NativeSourceStamp(provider.Connection, store.InstanceId, provider.Connection.IdentityRef, "fixture-owner");
            edits = new(async (connection, ct) =>
            {
                if (Interlocked.Increment(ref acquisitions) == parkAt)
                {
                    workerParked.SetResult();
                    await workerRelease.Task.WaitAsync(ct);
                }
                return connection == store.InstanceId
                    ? Result<ReviewedEditSource>.Ok(new(workspace, stamp, store, _ => Task.FromResult(Result<bool>.Ok(!Denied))))
                    : Result<ReviewedEditSource>.Fail(ErrorCode.PolicyViolation, "Not authorized.");
            }, NullLogger<ReviewedFieldEdits>.Instance, timeout.Token);
            pipeName = $"twig-test-edit-{Guid.NewGuid():N}";
            boot = Guid.NewGuid();
            var endpoint = new OwnerCommandEndpoint(boot, root, Benches, fieldEdits: edits);
            listener = new(pipeName, endpoint.ServeAsync, default);
        }

        internal async Task RestartOwner()
        {
            await listener.DisposeAsync();
            StartOwner();
        }

        internal void ParkWorker() => parkAt = acquisitions + 2;
        internal void ReleaseWorker() => workerRelease.TrySetResult();
        internal Task Drain() => edits.DrainAsync().WaitAsync(timeout.Token);

        internal async Task SendAndDisconnectAfterAdmission(Guid handle)
        {
            using (var pipe = await Connect())
            {
                await Write(pipe, "submit", handle, null);
                await workerParked.Task.WaitAsync(timeout.Token);
            }
        }

        internal Task<FieldEditReply> Prepare(FieldValues? fields = null) => Send("prepare", null, fields ?? Title("reviewed"));

        internal async Task<FieldEditReply> Send(string operation, Guid? handle, FieldValues? fields = null)
        {
            using var pipe = await Connect();
            await Write(pipe, operation, handle, fields);
            var (kind, response) = await CommandProtocol.ReadAsync(pipe, timeout.Token);
            kind.ShouldBe(FrameKind.FieldEditReply);
            return JsonSerializer.Deserialize(response, FieldEditJson.Default.FieldEditReply).ShouldNotBeNull();
        }

        private Task Write(Stream stream, string operation, Guid? handle, FieldValues? fields)
        {
            var request = new FieldEditRequest(1, operation, store.InstanceId, key.NativeId, handle,
                fields?.ToDictionary(pair => pair.Key, ItemReadField? (pair) => OwnerItemReadEndpoint.ToWire(pair.Value)));
            return CommandProtocol.WriteAsync(stream, FrameKind.FieldEdit,
                JsonSerializer.Serialize(request, FieldEditJson.Default.FieldEditRequest), timeout.Token);
        }

        private async Task<NamedPipeClientStream> Connect()
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(timeout.Token);
                await CommandProtocol.WriteAsync(pipe, FrameKind.Negotiate, "local-execution-v2", timeout.Token);
                (await CommandProtocol.ReadAsync(pipe, timeout.Token)).ShouldBe((FrameKind.Negotiate, $"local-execution-v2/{boot:D}"));
                return pipe;
            }
            catch { pipe.Dispose(); throw; }
        }

        internal async Task<WorkItem> ReadItem()
            => Require(await provider.ReadAsync(provider.Connection, [key], timeout.Token, captureOnly: true)).Items.Single();

        internal async Task<LocalEdits?> ReadDraft()
            => Require(await workspace.SnapshotAsync(timeout.Token)).RetainedItems.OfType<LocalEdits>().SingleOrDefault();

        internal async Task<LocalEdits> RetainEdit(FieldValues changes)
            => Require(await workspace.StageEditAsync(key, changes, timeout.Token));

        internal async Task CompetingEdit(FieldValues fields)
        {
            var otherStore = Require(await SqliteStore.CreateAsync(Path.Combine(root, $"other-{Guid.NewGuid():N}.db"), timeout.Token));
            var otherProvider = new NativeProvider(authority, otherStore);
            var current = await ReadItem();
            var schema = Require(await otherProvider.DiscoverSchemaAsync(provider.Connection, timeout.Token));
            var plan = new Plan(provider.Connection, schema.Fingerprint, 0,
                [new("competing", OpKind.Batch, key, current.Revision, fields, concurrency: ConcurrencyMode.ExactRevision)]);
            Require(await otherProvider.ImportAsync(plan, timeout.Token));
            Require(await otherProvider.ApplyAsync(plan, 0, Guid.NewGuid(), timeout.Token)).Status.ShouldBe(OpStatus.Applied);
        }

        public async ValueTask DisposeAsync()
        {
            ReleaseWorker();
            await listener.DisposeAsync();
            await timeout.CancelAsync();
            await edits.DrainAsync();
            timeout.Dispose();
            Directory.Delete(root, recursive: true);
        }

        private static T Require<T>(Result<T> result)
        {
            result.IsSuccess.ShouldBeTrue(result.IsSuccess ? "" : result.Error.Message);
            return result.Value;
        }
    }

    private sealed class ControlledMirror(SqliteStore store) : IStore
    {
        internal Func<Task>? BeforeEffect;
        internal Func<Task>? AfterEffect;
        internal bool WithholdAcknowledgement;
        internal int Attempts;
        private bool withholding;

        public Task<Result<StoreSnapshot>> ReadAsync(Connection connection, CancellationToken ct)
            => withholding ? Task.FromResult(Result<StoreSnapshot>.Fail(ErrorCode.Unavailable, "Original evidence withheld."))
                : store.ReadAsync(connection, ct);

        public async Task<Result<long>> CommitAsync(Connection connection, long expectedVersion, StoreSnapshot next, CancellationToken ct)
        {
            if (next.Journal.LastOrDefault()?.Status == OpStatus.Applied)
            {
                if (Interlocked.Exchange(ref AfterEffect, null) is { } afterEffect) await afterEffect();
                if (WithholdAcknowledgement)
                {
                    withholding = true;
                    return Result<long>.Fail(ErrorCode.Unavailable, "Original acknowledgement lost.");
                }
            }
            var saved = await store.CommitAsync(connection, expectedVersion, next, ct);
            if (saved.IsSuccess && next.Journal.LastOrDefault()?.Status == OpStatus.Applying)
            {
                Attempts++;
                if (Interlocked.Exchange(ref BeforeEffect, null) is { } beforeEffect) await beforeEffect();
            }
            return saved;
        }
    }
}
