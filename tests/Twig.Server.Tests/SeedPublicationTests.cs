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

public sealed class SeedPublicationTests
{
    [Fact]
    public async Task ReconnectSettlesTheOriginalSeedAfterLostReplyWithoutAnotherCreate()
    {
        await using var fixture = await Fixture.OpenAsync();
        var prepared = await fixture.Send("prepare");
        prepared.Outcome.ShouldBe("prepared");
        prepared.Review.ShouldNotBeNull().Fields[NativeProvider.Title].Value.GetString().ShouldBe("same title");
        var handle = prepared.Handle.ShouldNotBeNull();
        var otherReview = (await fixture.Send("prepare")).Handle.ShouldNotBeNull();
        fixture.Mirror.Attempts.ShouldBe(0);

        await fixture.DisconnectBeforeDispatch(handle);
        var pending = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        pending.InFlight.ShouldBeTrue();
        pending.Settlement.ShouldBe("unresolved");
        fixture.Mirror.Attempts.ShouldBe(0);
        fixture.ReleaseWorker();
        await fixture.RestartOwner();

        var result = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        result.Original.ShouldBe("acknowledged");
        result.Evidence.ShouldBe("attributed");
        result.Settlement.ShouldBe("settled");
        result.PublishedKey.ShouldNotBeNull().Id.ShouldBe(fixture.OriginalIssuedId);
        (await fixture.SeedRetained()).ShouldBeFalse();
        (await fixture.Send("submit", handle)).Outcome.ShouldBe("already-admitted");
        (await fixture.Send("submit", otherReview)).Outcome.ShouldBe("review-required");
        (await fixture.Send("observe", handle)).Observation.ShouldBe(result);
        fixture.Mirror.Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task DeniedObservationDoesNotRevealEvidenceOrSettleTheSeed()
    {
        await using var fixture = await Fixture.OpenAsync();
        var handle = (await fixture.Send("prepare")).Handle.ShouldNotBeNull();
        await fixture.SubmitAndLoseReply(handle);
        fixture.Denied = true;
        var reads = fixture.Mirror.Reads;

        var denied = await fixture.Send("observe", handle);
        denied.Outcome.ShouldBe("denied");
        denied.Handle.ShouldBeNull();
        denied.Observation.ShouldBeNull();
        fixture.Mirror.Reads.ShouldBe(reads);
        (await fixture.SeedRetained()).ShouldBeTrue();
        fixture.Mirror.Attempts.ShouldBe(1);

        fixture.Denied = false;
        (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull().Settlement.ShouldBe("settled");
    }

    [Fact]
    public async Task AnExistingSameTitleDoesNotSettleWhenOriginalEvidenceIsUnavailable()
    {
        await using var fixture = await Fixture.OpenAsync();
        var handle = (await fixture.Send("prepare")).Handle.ShouldNotBeNull();
        var alternate = (await fixture.Send("prepare")).Handle.ShouldNotBeNull();
        await fixture.SubmitAndLoseReply(handle);
        (await fixture.ReadCreatedItem()).Fields[NativeProvider.Title].Text.ShouldBe("same title");
        fixture.Mirror.WithholdEvidence = true;
        await fixture.RestartOwner();

        var result = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        result.Original.ShouldBe("uncertain");
        result.Evidence.ShouldBe("inconclusive");
        result.PublishedKey.ShouldBeNull();
        result.Settlement.ShouldBe("unresolved");
        (await fixture.Send("submit", handle)).Outcome.ShouldBe("already-admitted");
        (await fixture.Send("submit", alternate)).Outcome.ShouldBe("review-required");
        (await fixture.SeedRetained()).ShouldBeTrue();
        fixture.Mirror.Attempts.ShouldBe(1);
    }

    [Theory]
    [InlineData("updated title")]
    [InlineData("same title")]
    public async Task ChangedDraftRequiresAReviewBeforeAnyCreate(string finalTitle)
    {
        await using var fixture = await Fixture.OpenAsync();
        var previous = (await fixture.Send("prepare")).Handle.ShouldNotBeNull();
        await fixture.ChangeSeedTitle("updated title");
        if (finalTitle == "same title") await fixture.ChangeSeedTitle(finalTitle);

        (await fixture.Send("submit", previous)).Outcome.ShouldBe("review-required");
        (await fixture.Send("observe", previous)).Observation.ShouldNotBeNull().Original.ShouldBe("not-dispatched");
        fixture.Mirror.Attempts.ShouldBe(0);
        var current = await fixture.Send("prepare");
        current.Review.ShouldNotBeNull().Fields[NativeProvider.Title].Value.GetString().ShouldBe(finalTitle);
        current.Handle.ShouldNotBe(previous);
    }

    [Fact]
    public async Task RestagingAfterAdmissionClosesTheOriginalDispatchBarrier()
    {
        await using var fixture = await Fixture.OpenAsync();
        var handle = (await fixture.Send("prepare")).Handle.ShouldNotBeNull();
        await fixture.DisconnectBeforeDispatch(handle);
        await fixture.ChangeSeedTitle("updated title");
        await fixture.ChangeSeedTitle("same title");
        fixture.ReleaseWorker();
        await fixture.RestartOwner();

        var result = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        result.Original.ShouldBe("not-dispatched");
        result.Settlement.ShouldBe("unresolved");
        fixture.Mirror.IssuedId.ShouldBeNull();
        (await fixture.SeedRetained()).ShouldBeTrue();
    }

    [Theory]
    [InlineData("newer local intent")]
    [InlineData("same title")]
    public async Task OriginalAttributionDoesNotClearNewerSeedIntent(string finalTitle)
    {
        await using var fixture = await Fixture.OpenAsync();
        var handle = (await fixture.Send("prepare")).Handle.ShouldNotBeNull();
        await fixture.SubmitAndLoseReply(handle);
        await fixture.ChangeSeedTitle("newer local intent");
        if (finalTitle == "same title") await fixture.ChangeSeedTitle(finalTitle);
        await fixture.RestartOwner();

        var observed = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        observed.Original.ShouldBe("acknowledged");
        observed.PublishedKey.ShouldNotBeNull().Id.ShouldBe(fixture.OriginalIssuedId);
        observed.Settlement.ShouldBe("preserved");
        (await fixture.ReadSeed()).ShouldNotBeNull().Fields[NativeProvider.Title].Text.ShouldBe(finalTitle);
        fixture.Mirror.Attempts.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileDefersToOriginalObservationAndPreservesTheNewerSeed(bool observed)
    {
        await using var fixture = await Fixture.OpenAsync();
        var handle = (await fixture.Send("prepare")).Handle.ShouldNotBeNull();
        await fixture.SubmitAndLoseReply(handle);
        await fixture.ChangeSeedTitle("newer local intent");
        await fixture.ChangeSeedTitle("same title");
        if (observed)
            (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull().Settlement.ShouldBe("preserved");
        var reads = fixture.Mirror.Reads;

        (await fixture.ReconcileSeeds()).ShouldBe(0);
        fixture.Mirror.Reads.ShouldBe(reads);
        (await fixture.SeedRetained()).ShouldBeTrue();
        var original = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        original.PublishedKey.ShouldNotBeNull().Id.ShouldBe(fixture.OriginalIssuedId);
        original.Settlement.ShouldBe("preserved");
        fixture.Mirror.Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task ReconcileStillSettlesAnIndependentLegacyCreate()
    {
        await using var fixture = await Fixture.OpenAsync();
        var handle = (await fixture.Send("prepare")).Handle.ShouldNotBeNull();
        await fixture.SubmitAndLoseReply(handle);
        var legacy = await fixture.CreateVerifiedLegacySeed();

        (await fixture.ReconcileSeeds()).ShouldBe(1);
        (await fixture.ReadSeed(legacy)).ShouldBeNull();
        (await fixture.SeedRetained()).ShouldBeTrue();
        var original = (await fixture.Send("observe", handle)).Observation.ShouldNotBeNull();
        original.PublishedKey.ShouldNotBeNull().Id.ShouldBe(fixture.OriginalIssuedId);
        original.Settlement.ShouldBe("settled");
    }

    [Theory]
    [InlineData("submit", null, 1, "invalid-request")]
    [InlineData("observe", "00000000-0000-0000-0000-000000000000", 1, "invalid-request")]
    [InlineData("prepare", "12345678-1234-1234-1234-123456789012", 1, "invalid-request")]
    [InlineData("prepare", null, 2, "unsupported-version")]
    public async Task InvalidRequestsCannotAdmitPublication(string operation, string? handle, int version, string outcome)
    {
        await using var fixture = await Fixture.OpenAsync();
        var result = await fixture.Send(operation, handle is null ? null : Guid.Parse(handle), version);
        result.Outcome.ShouldBe(outcome);
        result.Handle.ShouldBeNull();
        result.Observation.ShouldBeNull();
        fixture.Mirror.Attempts.ShouldBe(0);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), $"twig-seed-publication-{Guid.NewGuid():N}");
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        private readonly TaskCompletionSource workerParked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource workerReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private SqliteStore store = null!;
        private CoreWorkspace workspace = null!;
        private NativeProvider provider = null!;
        private CommandListener listener = null!;
        private OwnerCommandEndpoint owner = null!;
        private Seed seed = null!;
        private string pipeName = "";
        private Guid boot;
        private int acquisitions;
        private int parkAt;
        internal volatile bool Denied;
        internal ControlledMirror Mirror { get; private set; } = null!;
        internal string OriginalIssuedId => Mirror.IssuedId.ShouldNotBeNull();

        internal static async Task<Fixture> OpenAsync()
        {
            var fixture = new Fixture();
            await fixture.Initialize();
            return fixture;
        }

        private async Task Initialize()
        {
            Directory.CreateDirectory(root);
            var authority = Require(await NativeAuthority.CreateAsync(Path.Combine(root, "authority.db"), timeout.Token));
            store = Require(await SqliteStore.CreateAsync(Path.Combine(root, "core.db"), timeout.Token));
            Mirror = new(store);
            provider = new(authority, Mirror);
            workspace = new(provider.Connection, provider, store, new ConfiguredPolicyProjectionSource(root),
                provider.Connection.IdentityRef, root, store.InstanceId);
            seed = Require(await workspace.StageSeedAsync(NativeProvider.ItemType, FieldValues.Empty
                .Set(NativeProvider.Title, FieldValue.String("same title"))
                .Set(NativeProvider.StateField, FieldValue.String("Open")), timeout.Token));
            StartOwner();
        }

        private void StartOwner()
        {
            var stamp = new NativeSourceStamp(provider.Connection, store.InstanceId, provider.Connection.IdentityRef, "fixture-owner");
            var seeds = new ReviewedSeedPublications(async (connection, ct) =>
            {
                if (Interlocked.Increment(ref acquisitions) == parkAt)
                {
                    workerParked.SetResult();
                    await workerReleased.Task.WaitAsync(ct);
                }
                return connection == store.InstanceId
                    ? Result<ReviewedEditSource>.Ok(new(workspace, stamp, store, _ => Task.FromResult(Result<bool>.Ok(!Denied))))
                    : Result<ReviewedEditSource>.Fail(ErrorCode.PolicyViolation, "Not authorized.");
            }, NullLogger<ReviewedSeedPublications>.Instance, timeout.Token);
            pipeName = $"twig-test-seed-{Guid.NewGuid():N}";
            boot = Guid.NewGuid();
            owner = new(boot, root, new UserBenchStore(Path.Combine(root, "missing", "benches.db")), seedPublications: seeds);
            listener = new(pipeName, owner.ServeAsync, default);
        }

        internal async Task RestartOwner()
        {
            await owner.DrainAsync();
            await listener.DisposeAsync();
            StartOwner();
        }

        internal async Task DisconnectBeforeDispatch(Guid handle)
        {
            parkAt = acquisitions + 2;
            using var pipe = await Connect();
            await Write(pipe, "submit", handle);
            await workerParked.Task.WaitAsync(timeout.Token);
        }

        internal void ReleaseWorker() => workerReleased.TrySetResult();

        internal async Task SubmitAndLoseReply(Guid handle)
        {
            using (var pipe = await Connect())
            {
                await Write(pipe, "submit", handle);
                await Mirror.AfterCreate.Task.WaitAsync(timeout.Token);
            }
            await owner.DrainAsync();
        }

        internal async Task<SeedPublicationReply> Send(string operation, Guid? handle = null, int version = 1)
        {
            using var pipe = await Connect();
            await Write(pipe, operation, handle, version);
            var (kind, response) = await CommandProtocol.ReadAsync(pipe, timeout.Token);
            kind.ShouldBe(FrameKind.SeedPublicationReply);
            return JsonSerializer.Deserialize(response, SeedPublicationJson.Default.SeedPublicationReply).ShouldNotBeNull();
        }

        private Task Write(Stream stream, string operation, Guid? handle, int version = 1)
            => CommandProtocol.WriteAsync(stream, FrameKind.SeedPublication,
                JsonSerializer.Serialize(new SeedPublicationRequest(version, operation, store.InstanceId, seed.Key.LocalId, handle),
                    SeedPublicationJson.Default.SeedPublicationRequest), timeout.Token);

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

        internal async Task<bool> SeedRetained() => await ReadSeed() is not null;

        internal async Task<int> ReconcileSeeds()
            => Require(await workspace.ReconcileSeedsAsync(timeout.Token));

        internal async Task<Seed?> ReadSeed(ItemKey? key = null)
            => Require(await workspace.SnapshotAsync(timeout.Token)).RetainedItems.OfType<Seed>()
                .SingleOrDefault(value => value.Key == (key ?? seed.Key));

        internal async Task<ItemKey> CreateVerifiedLegacySeed()
        {
            var legacy = Require(await workspace.StageSeedAsync(seed.Type,
                seed.Fields.Set(NativeProvider.Title, FieldValue.String("legacy seed")), timeout.Token));
            var preview = Require(await workspace.PreviewDraftAsync(legacy.Key, timeout.Token));
            var result = Require(await workspace.ApplyAsync(preview.Plan.ShouldNotBeNull(), timeout.Token));
            result.EffectsVerified.ShouldBeTrue(result.Error?.Message);
            return legacy.Key;
        }

        internal async Task<WorkItem> ReadCreatedItem()
            => Require(await provider.ReadAsync(provider.Connection,
                [ItemKey.Remote(provider.Connection.Provider, provider.Connection.ResourceScope, OriginalIssuedId)],
                timeout.Token, captureOnly: true)).Items.Single();

        internal async Task ChangeSeedTitle(string title)
            => Require(await workspace.StageSeedAsync(seed.Type,
                FieldValues.Empty.Set(NativeProvider.Title, FieldValue.String(title)), timeout.Token, seed.Key.LocalId));

        public async ValueTask DisposeAsync()
        {
            ReleaseWorker();
            await listener.DisposeAsync();
            await timeout.CancelAsync();
            await owner.DrainAsync();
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
        internal readonly TaskCompletionSource AfterCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Attempts;
        internal int Reads;
        internal string? IssuedId;
        internal bool WithholdEvidence;

        public Task<Result<StoreSnapshot>> ReadAsync(Connection connection, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            return WithholdEvidence
                ? Task.FromResult(Result<StoreSnapshot>.Fail(ErrorCode.Unavailable, "Original evidence unavailable."))
                : store.ReadAsync(connection, ct);
        }

        public async Task<Result<long>> CommitAsync(Connection connection, long expectedVersion, StoreSnapshot next, CancellationToken ct)
        {
            var row = next.Journal.LastOrDefault();
            if (row is { Status: OpStatus.Applied } && Interlocked.CompareExchange(ref IssuedId,
                    row.Receipts.Single().PublishedKey.ShouldNotBeNull().NativeId, null) is null)
            {
                AfterCreate.SetResult();
                return Result<long>.Fail(ErrorCode.Unavailable, "Original acknowledgement lost before Twig's local receipt commit.");
            }
            var saved = await store.CommitAsync(connection, expectedVersion, next, ct);
            if (saved.IsSuccess && row is { Status: OpStatus.Applying }) Interlocked.Increment(ref Attempts);
            return saved;
        }
    }
}
