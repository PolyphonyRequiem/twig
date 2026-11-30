using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Twig.Commands;
using Twig.Core;
using Twig.DependencyInjection;
using Twig.Infrastructure.Auth;
using Twig.Infrastructure.Config;
using Twig.Infrastructure.Persistence;
using Twig.Infrastructure.Serialization;
using Twig.Infrastructure.Services;
using Twig.Store.Sqlite;
using Xunit;

namespace Twig.Cli.Tests.Commands;

public sealed partial class NativePublicationConsumerTests
{
    [Fact]
    public async Task NativeRetainedTeamCalendarsResolveNestedBenchRulesAndExclusionsWithoutLastTeamWins()
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        var shared = UserBenchStore.ForRegistry(_bindings.RegistryPath);
        var teamA = "aaaaaaaa-1111-1111-1111-111111111111";
        var teamB = "bbbbbbbb-2222-2222-2222-222222222222";
        var now = DateTimeOffset.UtcNow;
        PlanningMetadata Calendar(string team, string path) => new(now, [],
            [new(path, now.AddDays(-1), now.AddDays(1))], [], team);
        Query Current(string team) => new(QueryKind.Iteration, "System.IterationPath", FieldValue.Strings(["@Current"]), planningTeam: team);
        var a = ItemKey.Remote(connection.Provider, connection.ResourceScope, "42");
        var b = ItemKey.Remote(connection.Provider, connection.ResourceScope, "43");
        WorkItem Item(ItemKey key, string iteration) => new(key, "Fixture.Task",
            FieldValues.Empty.Set("System.IterationPath", FieldValue.String(iteration)), new(key, "1"), true);
        (await store.CommitAsync(connection, 0, new(1, [Item(a, "Project\\A"), Item(b, "Project\\B")]), default)).IsSuccess.ShouldBeTrue();
        (await shared.SavePlanningAsync(connection, teamA, Calendar(teamA, "Project\\A"))).IsSuccess.ShouldBeTrue();
        (await shared.SavePlanningAsync(connection, teamB, Calendar(teamB, "Project\\B"))).IsSuccess.ShouldBeTrue();
        var foreign = new Connection(new("github"), "api", "repo", "foreign");
        var foreignRule = new Selector(SelectorKind.Query, query: Current("unknown"), connection: foreign);
        var definition = (await shared.SaveAsync(new(Guid.NewGuid(), "Several team calendars", [
            new(SelectorKind.Query, query: new(QueryKind.And, children: [new(QueryKind.All),
                new(QueryKind.Or, children: [Current(teamA), Current(teamB)])]), connection: connection),
            new(SelectorKind.Query, query: Current(teamB), connection: connection), foreignRule]), 0)).Value;
        (await shared.ReadPlanningAsync(connection, teamA)).Value.Metadata!.Iterations.Single().Path.ShouldBe("Project\\A");
        (await shared.ReadPlanningAsync(connection, teamB)).Value.Metadata!.Iterations.Single().Path.ShouldBe("Project\\B");
        var observed = await ReadSource(paths, schema: true);
        observed.IsSuccess.ShouldBeTrue(observed.IsSuccess ? "" : observed.Error.Message);
        var resolved = Twig.Core.Core.ResolveBench(definition, observed.Value.Snapshot, observed.Value.Schema!.Value, now);
        resolved.IsSuccess.ShouldBeTrue(resolved.IsSuccess ? "" : resolved.Error.Message);
        resolved.Value.ShouldBe([a, b]);
        var visible = Twig.Core.Core.ApplyViewExclusions(resolved.Value,
            [new(SelectorKind.Query, query: new(QueryKind.And, children: [new(QueryKind.All), Current(teamB)]), connection: connection)],
            observed.Value.Snapshot, observed.Value.Schema.Value, now);
        visible.IsSuccess.ShouldBeTrue(visible.IsSuccess ? "" : visible.Error.Message);
        visible.Value.ShouldBe([a]);
        (await shared.SavePlanningAsync(connection, teamB, Calendar(teamB, "Project\\B refreshed"))).IsSuccess.ShouldBeTrue();
        (await shared.ReadPlanningAsync(connection, teamA)).Value.Metadata!.Iterations.Single().Path.ShouldBe("Project\\A");
        BenchCodec.Serialize((await shared.ReadAsync()).Value.Benches.Single()).ShouldBe(BenchCodec.Serialize(definition));
        _transport.CommittedWrites.ShouldBe(0);
        _transport.PostCount.ShouldBe(0);
    }

    [Fact]
    public async Task CachedNativeReadCanShareCheckoutLeaseWithoutCallingProvider()
    {
        var (paths, _, _) = await RelationshipWorkspaceAsync();
        var initial = (await ReadSource(paths)).Value;
        var requests = _transport.TotalRequests;
        using var shared = ConnectionOperationGate.Acquire(paths.RepoRoot);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cached = await ReadSource(paths, initial.Source, ct: budget.Token);
        cached.IsSuccess.ShouldBeTrue(cached.IsSuccess ? "" : cached.Error.Message);
        cached.Value.Source.ShouldBe(initial.Source);
        _transport.TotalRequests.ShouldBe(requests);
        Should.Throw<ConnectionBindingResolutionException>(() =>
            ConnectionOperationGate.Acquire(paths.RepoRoot, exclusive: true).Dispose());
    }

    [Fact]
    public async Task NativeOnlineReadUsesFreshRemoteAccessWithoutSchemaCrawlAndExplicitSchemaReadRemainsFull()
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        var initial = (await ReadSource(paths)).Value;
        var before = (await store.ReadAsync(connection, default)).Value;
        _transport.ObservedPaths.Clear();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var online = await ReadSourceOnline(paths, initial.Source, budget.Token);
        online.IsSuccess.ShouldBeTrue(online.IsSuccess ? "" : online.Error.Message);
        online.Value.Source.ShouldBe(initial.Source);
        online.Value.Schema.ShouldBeNull();
        online.Value.SchemaObservedAt.ShouldBeNull();
        online.Value.Snapshot.Version.ShouldBe(before.Version);
        _transport.ObservedPaths.ShouldContain(path => path.EndsWith("/_apis/connectionData"));
        _transport.ObservedPaths.ShouldContain(path => path.Contains("/_apis/projects/"));
        _transport.ObservedPaths.ShouldContain(path => path.EndsWith("/_apis/wit/workitemtypes"));
        _transport.ObservedPaths.ShouldAllBe(path => !path.Contains("/processes/") && !path.EndsWith("/fields")
            && !path.EndsWith("/rules") && !path.EndsWith("/layout") && !path.Contains("/workitemicons/"));
        _transport.ItemReadIds.ShouldBeEmpty();
        _transport.CommittedWrites.ShouldBe(0);
        (await store.ReadAsync(connection, default)).Value.Version.ShouldBe(before.Version);
        _transport.ObservedPaths.Clear();
        var full = await ReadSource(paths, initial.Source, schema: true);
        full.IsSuccess.ShouldBeTrue(full.IsSuccess ? "" : full.Error.Message);
        full.Value.Schema.ShouldNotBeNull();
        _transport.ObservedPaths.ShouldContain(path => path.EndsWith("/fields"));
        _transport.ObservedPaths.ShouldContain(path => path.EndsWith("/rules"));
        _transport.ObservedPaths.ShouldContain(path => path.EndsWith("/layout"));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task NativeOnlineReadRefusesPermissionFailureAndChangedRemotePrincipal(int status)
    {
        var (paths, _, _) = await RelationshipWorkspaceAsync();
        var initial = (await ReadSource(paths)).Value;
        if (status == 0) _transport.ObservedPrincipalOverride = Sibling;
        else _transport.ReadAccessFailure = (System.Net.HttpStatusCode)status;
        var result = await ReadSourceOnline(paths, initial.Source);
        result.IsSuccess.ShouldBeFalse();
        if (status != 0) result.Error.Evidence.ShouldContain("http:" + status);
        _transport.CommittedWrites.ShouldBe(0);
        using var released = ConnectionOperationGate.Acquire(paths.RepoRoot, exclusive: true);
    }

    [Fact]
    public async Task NativeOnlineReadRequiresCapturedStampAndRevalidatesAuthorityAfterRemoteProbe()
    {
        var (paths, _, _) = await RelationshipWorkspaceAsync();
        var initial = (await ReadSource(paths)).Value;
        (await NativeSourceReader.ReadOnlineAsync(paths.RepoRoot, null!)).Error.Code.ShouldBe(ErrorCode.InvalidInput);
        (await ReadSourceOnline(paths, initial.Source with { PrincipalId = Sibling })).Error.Code.ShouldBe(ErrorCode.Conflict);
        _transport.AfterReadAccess = async () =>
        {
            var path = Path.Combine(paths.TwigDir, CoreWorkspaceFactory.FileName);
            var marker = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path), CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument)!;
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(marker with { PrincipalId = Sibling },
                CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument));
        };
        (await ReadSourceOnline(paths, initial.Source)).Error.Code.ShouldBe(ErrorCode.Conflict);
        _transport.CommittedWrites.ShouldBe(0);
    }

    [Fact]
    public async Task NativeOnlineReadCancellationCannotReleaseContentOrRetainTheOperationLease()
    {
        var (paths, _, _) = await RelationshipWorkspaceAsync();
        var initial = (await ReadSource(paths)).Value;
        using var cancellation = new CancellationTokenSource();
        _transport.AfterReadAccess = () => { cancellation.Cancel(); return Task.CompletedTask; };
        await Should.ThrowAsync<OperationCanceledException>(() => ReadSourceOnline(paths, initial.Source, cancellation.Token));
        using var released = ConnectionOperationGate.Acquire(paths.RepoRoot, exclusive: true);
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("401")]
    [InlineData("403")]
    [InlineData("changed-source")]
    public async Task NativeOnlineReadWaitsForActiveOperationThenRevalidatesAuthority(string outcome)
    {
        var (paths, _, _) = await RelationshipWorkspaceAsync();
        var initial = (await ReadSource(paths)).Value;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var active = new FileStream(Path.Combine(paths.TwigDir, "binding-operation.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var requests = _transport.TotalRequests;
        var reading = ReadSourceOnline(paths, initial.Source, budget.Token);
        try
        {
            reading.IsCompleted.ShouldBeFalse("a busy checkout is not an unavailable connection");
            _transport.TotalRequests.ShouldBe(requests, "no provider operation may start before the lease is acquired");
            if (outcome == "changed-source")
            {
                var path = Path.Combine(paths.TwigDir, CoreWorkspaceFactory.FileName);
                var marker = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path),
                    CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument)!;
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(marker with { PrincipalId = Sibling },
                    CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument));
            }
            else if (outcome is "401" or "403")
                _transport.ReadAccessFailure = (System.Net.HttpStatusCode)int.Parse(outcome, System.Globalization.CultureInfo.InvariantCulture);
        }
        finally { active.Dispose(); }
        var observed = await reading.WaitAsync(budget.Token);
        if (outcome == "ready")
        {
            observed.IsSuccess.ShouldBeTrue(observed.IsSuccess ? "" : observed.Error.Message);
            observed.Value.Source.ShouldBe(initial.Source);
            _transport.ObservedPaths.ShouldContain(path => path.EndsWith("/_apis/connectionData"));
        }
        else
        {
            observed.IsSuccess.ShouldBeFalse();
            if (outcome == "changed-source") _transport.TotalRequests.ShouldBe(requests);
            else observed.Error.Evidence.ShouldContain("http:" + outcome);
        }
        _transport.CommittedWrites.ShouldBe(0);
        _transport.PostCount.ShouldBe(0);
        using var released = ConnectionOperationGate.Acquire(paths.RepoRoot, exclusive: true);
    }

    [Fact]
    public async Task NativeReadWaitingForActiveOperationHonorsCancellationWithoutProviderAccess()
    {
        var (paths, _, _) = await RelationshipWorkspaceAsync();
        var initial = (await ReadSource(paths)).Value;
        using var cancellation = new CancellationTokenSource();
        using var active = new FileStream(Path.Combine(paths.TwigDir, "binding-operation.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var requests = _transport.TotalRequests;
        var reading = ReadSourceOnline(paths, initial.Source, cancellation.Token);
        try
        {
            reading.IsCompleted.ShouldBeFalse();
            cancellation.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(5)));
            _transport.TotalRequests.ShouldBe(requests);
            Should.Throw<IOException>(() => new FileStream(Path.Combine(paths.TwigDir, "binding-operation.lock"),
                FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
        }
        finally { cancellation.Cancel(); active.Dispose(); }
        (await ReadSourceOnline(paths, initial.Source)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task NativeSourcePlanningBrowsePersistsReferenceEvidenceWithoutReplayingQueriesOnCachedReads()
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        var initial = (await ReadSource(paths)).Value;
        void Configure(IServiceCollection services)
        {
            services.AddSingleton<IConnectionBindingService>(_bindings);
            services.AddSingleton(new CoreTransportOverride(_transport.NewHandle));
        }
        var choices = await NativeSourceReader.DiscoverPlanningSourcesAsync(paths.RepoRoot, initial.Source, Configure, default);
        choices.IsSuccess.ShouldBeTrue(choices.IsSuccess ? "" : choices.Error.Message);
        choices.Value.PlanningSources.ShouldNotBeNull().Entries.ShouldContain(source => source.Id == PrincipalTransport.SavedQuery);
        var team = choices.Value.PlanningSources!.Team;
        var first = await NativeSourceReader.BrowsePlanningAsync(paths.RepoRoot, initial.Source, PlanningSourceKind.SavedQuery,
            PrincipalTransport.SavedQuery, team, Configure, default);
        first.IsSuccess.ShouldBeTrue(first.IsSuccess ? "" : first.Error.Message);
        first.Value.PlanningBrowse.ShouldNotBeNull().Items.Single().NativeId.ShouldBe("42");
        first.Value.Snapshot.Benches.ShouldBeEmpty("native browse must never create a Bench");
        var shared = UserBenchStore.ForRegistry(_bindings.RegistryPath);
        var bench = (await shared.SaveAsync(new(Guid.NewGuid(), "Native reference",
            [new(SelectorKind.Query, query: new(QueryKind.SavedQuery, value: FieldValue.String(PrincipalTransport.SavedQuery), planningTeam: team),
                connection: connection)]), 0)).Value;
        var definition = BenchCodec.Serialize(bench);
        var queryReads = _transport.ObservedPaths.Count(path => path.EndsWith("/wiql/" + PrincipalTransport.SavedQuery, StringComparison.Ordinal));
        _transport.ItemReadIds.Clear();
        var cached = await ReadSource(paths, initial.Source, schema: true);
        cached.IsSuccess.ShouldBeTrue(cached.IsSuccess ? "" : cached.Error.Message);
        Twig.Core.Core.ResolveBench(cached.Value.Snapshot.Benches.Single(), cached.Value.Snapshot, cached.Value.Schema!.Value)
            .Value.Single().NativeId.ShouldBe("42");
        _transport.ItemReadIds.ShouldBeEmpty();
        _transport.ObservedPaths.Count(path => path.EndsWith("/wiql/" + PrincipalTransport.SavedQuery, StringComparison.Ordinal)).ShouldBe(queryReads);
        _transport.SavedQueryItems = [43];
        var refreshed = await NativeSourceReader.BrowsePlanningAsync(paths.RepoRoot, initial.Source, PlanningSourceKind.SavedQuery,
            PrincipalTransport.SavedQuery, team, Configure, default);
        refreshed.IsSuccess.ShouldBeTrue(refreshed.IsSuccess ? "" : refreshed.Error.Message);
        refreshed.Value.Schema.ShouldBeNull();
        var retainedSchema = cached.Value.Schema!.Value with { Memberships = refreshed.Value.Memberships,
            Planning = refreshed.Value.Planning, PlanningCalendars = refreshed.Value.PlanningCalendars };
        Twig.Core.Core.ResolveBench(refreshed.Value.Snapshot.Benches.Single(), refreshed.Value.Snapshot, retainedSchema)
            .Value.Single().NativeId.ShouldBe("43");
        BenchCodec.Serialize((await shared.ReadAsync()).Value.Benches.Single()).ShouldBe(definition);
        (await store.ReadAsync(connection, default)).Value.Benches.ShouldBeEmpty();
        (await store.ReadAsync(connection, default)).Value.Plans.ShouldBeEmpty();
        (await store.ReadAsync(connection, default)).Value.Journal.ShouldBeEmpty();
        File.Exists(Path.Combine(paths.TwigDir, "core-context.json")).ShouldBeFalse();
        _transport.CommittedWrites.ShouldBe(0);
        _transport.PostCount.ShouldBe(0);
    }

    [Fact]
    public async Task NativeSourcePlanningBrowseRevalidatesAuthorityAfterAcquisitionBeforeReleasingContent()
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        var initial = (await ReadSource(paths)).Value;
        void Configure(IServiceCollection services)
        {
            services.AddSingleton<IConnectionBindingService>(_bindings);
            services.AddSingleton(new CoreTransportOverride(_transport.NewHandle));
        }
        var choices = (await NativeSourceReader.DiscoverPlanningSourcesAsync(paths.RepoRoot, initial.Source, Configure, default)).Value;
        _transport.BeforePlanningBatchResponse = async () =>
        {
            var path = Path.Combine(paths.TwigDir, CoreWorkspaceFactory.FileName);
            var marker = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path), CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument)!;
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(marker with { PrincipalId = Sibling },
                CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument));
        };
        var result = await NativeSourceReader.BrowsePlanningAsync(paths.RepoRoot, initial.Source, PlanningSourceKind.SavedQuery,
            PrincipalTransport.SavedQuery, choices.PlanningSources!.Team, Configure, default);
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(ErrorCode.Conflict);
        (await store.ReadAsync(connection, default)).Value.Version.ShouldBe(0, "replaced authority must refuse before mirroring acquired items");
        (await UserBenchStore.ForRegistry(_bindings.RegistryPath).ReadMembershipsAsync(connection,
            (await TwigConfiguration.LoadSplitAsync(paths)).Team, default))
            .Value.ShouldBeEmpty("replaced authority must refuse before saving source/team membership");
        _transport.CommittedWrites.ShouldBe(0);
        _transport.PatchAttempts.ShouldBe(0);
        using var released = ConnectionOperationGate.Acquire(paths.RepoRoot, exclusive: true);
    }

    [Fact]
    public async Task NativeSourceReadIgnoresLegacyContextAndRejectsReplacedAuthority()
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        var bench = new Twig.Core.Bench(Guid.NewGuid(), "Selected by panel", []);
        (await store.CommitAsync(connection, 0, new(1, benches: [bench]), default)).IsSuccess.ShouldBeTrue();
        var legacy = Path.Combine(paths.RepoRoot, ".twig", "core-context.json");
        byte[] opaque = [0xff, 0, 0xfe];
        await File.WriteAllBytesAsync(legacy, opaque);
        var capture = (await ReadSource(paths)).Value;
        void Configure(IServiceCollection services)
        {
            services.AddSingleton<IConnectionBindingService>(_bindings);
            services.AddSingleton(new CoreTransportOverride(_transport.NewHandle));
        }
        var requests = _transport.TotalRequests;
        (await NativeSourceReader.ReadAsync(paths.RepoRoot, capture.Source, false, Configure, default)).IsSuccess.ShouldBeTrue();
        (await NativeSourceReader.ReadAsync(paths.RepoRoot, capture.Source with { PrincipalId = "different" },
            false, Configure, default)).Error.Code.ShouldBe(ErrorCode.Conflict);
        (await File.ReadAllBytesAsync(legacy)).ShouldBe(opaque);
        _transport.TotalRequests.ShouldBe(requests);
        (await store.ReadAsync(connection, default)).Value.Version.ShouldBe(1);
    }

    [Fact]
    public async Task NativeSourceReadsTypedEvidenceWithoutChangingNativeState()
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        var key = ItemKey.Remote(connection.Provider, connection.ResourceScope, "42");
        var other = ItemKey.Remote(connection.Provider, connection.ResourceScope, "43");
        var item = new WorkItem(key, "Fixture.Task", FieldValues.Empty.Set("System.Title", FieldValue.String("Cached")),
            new(key, "1"), relationshipsComplete: true, resourcesComplete: true);
        var edge = new Relationship(key, other, "Native.ParentForward", RelationshipOrigin.Provider);
        var draft = new Seed(ItemKey.Local(Guid.NewGuid()), item.Type, item.Fields);
        var bench = new Twig.Core.Bench(Guid.NewGuid(), "Copy this scope", [new(SelectorKind.Pin, key)]);
        var plan = new Plan(connection, "retained-schema", 0,
            [new("keep", OpKind.Batch, key, item.Revision, item.Fields)]);
        var journal = JournalEntry.Planned(plan.Digest, 0);
        (await store.CommitAsync(connection, 0, new(1, [item], [edge], [draft], [plan], [journal],
            benches: [bench]), default)).IsSuccess.ShouldBeTrue();
        var before = (await store.ReadAsync(connection, default)).Value;
        var marker = await File.ReadAllBytesAsync(Path.Combine(paths.TwigDir, CoreWorkspaceFactory.FileName));
        File.Exists(Path.Combine(paths.TwigDir, "core-context.json")).ShouldBeFalse();
        var requests = _transport.TotalRequests;
        var handles = _transport.SourceHandlesDisposed;
        var local = await ReadSource(paths);
        local.IsSuccess.ShouldBeTrue(local.IsSuccess ? "" : local.Error.Message);
        local.Value.Source.Connection.ShouldBe(connection);
        local.Value.Source.StoreInstance.ShouldBe(store.InstanceId);
        local.Value.Source.PrincipalId.ShouldBe(Actor);
        local.Value.Schema.ShouldBeNull();
        local.Value.SchemaObservedAt.ShouldBeNull();
        _transport.TotalRequests.ShouldBe(requests, "local admission must not acquire/attest a PAT or make provider HTTP");
        _transport.SourceHandlesDisposed.ShouldBe(handles + 2);
        local.Value.Snapshot.Items.ShouldBe(before.Items);
        local.Value.Snapshot.Relationships.ShouldBe(before.Relationships);
        local.Value.Snapshot.RetainedItems.ShouldBe(before.RetainedItems);
        var observedBench = local.Value.Snapshot.Benches.ShouldHaveSingleItem();
        observedBench.Id.ShouldBe(bench.Id);
        observedBench.Name.ShouldBe(bench.Name);
        observedBench.Selectors.ShouldBe(bench.Selectors.Select(selector => new Selector(selector.Kind,
            selector.Item, selector.Query, selector.HierarchyRelation, connection)));
        local.Value.Snapshot.Journal.ShouldBe(before.Journal);

        var online = await ReadSource(paths, local.Value.Source, schema: true);
        online.IsSuccess.ShouldBeTrue(online.IsSuccess ? "" : online.Error.Message);
        online.Value.Source.ShouldBe(local.Value.Source);
        online.Value.Schema.ShouldNotBeNull().Value.Connection.ShouldBe(connection);
        online.Value.Schema.Value.Types.ShouldContain(type => type.Reference == "Fixture.Task");
        var layout = online.Value.Schema.Value.Types.Single(type => type.Reference == "Fixture.Task").Presentation
            .ShouldNotBeNull().Layout.ShouldNotBeNull();
        layout.Availability.ShouldBe(LayoutAvailability.Served);
        layout.SystemControls.Single().Id.ShouldBe("System.Title");
        online.Value.Schema.Value.Relations.ShouldContain(kind => kind.Shape == RelationShape.Hierarchy && kind.Directed);
        online.Value.Schema.Value.Fingerprint.ShouldNotBeNullOrWhiteSpace();
        online.Value.SchemaObservedAt.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(online.Value.CacheReadAt);
        _transport.WorkRequests.ShouldBe(0);
        _transport.PatchAttempts.ShouldBe(0);
        _transport.PostCount.ShouldBe(0);
        _transport.QueryAfterIds.ShouldBeEmpty();
        File.Exists(Path.Combine(paths.TwigDir, "core-context.json")).ShouldBeFalse();
        (await File.ReadAllBytesAsync(Path.Combine(paths.TwigDir, CoreWorkspaceFactory.FileName))).ShouldBe(marker);
        var after = (await store.ReadAsync(connection, default)).Value;
        after.Version.ShouldBe(before.Version);
        after.Plans.Select(value => value.Digest).ShouldBe(before.Plans.Select(value => value.Digest));
        after.Journal.ShouldBe(before.Journal);
    }

    [Theory]
    [InlineData("same-path-new-store")]
    [InlineData("new-path-same-store")]
    [InlineData("principal")]
    [InlineData("selection-revision")]
    [InlineData("attachment-revision")]
    [InlineData("storage-generation")]
    [InlineData("binding")]
    public async Task NativeSourceRefusesChangedOriginBeforeMetadata(string change)
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        var captured = await ReadSource(paths);
        captured.IsSuccess.ShouldBeTrue();
        var markerPath = Path.Combine(paths.TwigDir, CoreWorkspaceFactory.FileName);
        var document = JsonSerializer.Deserialize(await File.ReadAllTextAsync(markerPath),
            CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument)!;
        if (change == "same-path-new-store")
        {
            File.Move(document.DatabasePath, document.DatabasePath + ".original");
            var replacement = (await SqliteStore.CreateAsync(document.DatabasePath)).Value;
            replacement.InstanceId.ShouldNotBe(store.InstanceId);
            (await replacement.PinWorkspaceAsync(connection)).IsSuccess.ShouldBeTrue();
            (await replacement.ReadAsync(connection, default)).Value.Version.ShouldBe(captured.Value.Snapshot.Version);
            document = document with { DatabaseInstance = replacement.InstanceId };
        }
        else if (change == "new-path-same-store")
        {
            var copy = document.DatabasePath + ".copy";
            File.Copy(document.DatabasePath, copy);
            (await SqliteStore.OpenAsync(copy)).Value.InstanceId.ShouldBe(store.InstanceId);
            document = document with { DatabasePath = copy };
        }
        else if (change == "principal")
            document = document with { PrincipalId = Sibling };
        else if (change == "selection-revision")
        {
            var config = await TwigConfiguration.LoadSplitAsync(paths);
            var origin = await _bindings.ResolveAsync(config, paths);
            SwapSelection(config, origin.Binding.BindingId);
        }
        else if (change == "binding")
        {
            var config = await TwigConfiguration.LoadSplitAsync(paths);
            var selected = await _bindings.CreateBindingAsync(config.Organization, config.Project, "sibling", false);
            SwapSelection(config, selected.BindingId);
        }
        else if (change == "storage-generation")
        {
            var config = await TwigConfiguration.LoadSplitAsync(paths);
            var origin = await _bindings.ResolveAsync(config, paths);
            origin.StorageGeneration.ShouldBeNull();
            var generation = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(Path.Combine(paths.TwigDir, "cache"));
            await File.WriteAllTextAsync(Path.Combine(paths.TwigDir, "cache", MirrorAdmission.MarkerFile),
                JsonSerializer.Serialize(new MirrorAdmissionDocument(1, _bindings.RegistryPath,
                    origin.Operation.WorktreeFingerprint, origin.Binding.ConnectionRef, origin.Binding.BindingId,
                    generation, "admitted-" + generation + ".db"), TwigJsonContext.Default.MirrorAdmissionDocument));
        }
        else
        {
            var attachmentPath = Path.Combine(paths.TwigDir, "attachment.json");
            var attachment = JsonNode.Parse(await File.ReadAllTextAsync(attachmentPath))!;
            attachment["revision"] = attachment["revision"]!.GetValue<long>() + 1;
            await File.WriteAllTextAsync(attachmentPath, attachment.ToJsonString());
        }
        await File.WriteAllTextAsync(markerPath, JsonSerializer.Serialize(document,
            CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument));
        var requests = _transport.TotalRequests;
        var result = await ReadSource(paths, captured.Value.Source, schema: true);
        result.IsSuccess.ShouldBeFalse();
        result.Error.Message.ShouldNotContain(paths.RepoRoot);
        _transport.TotalRequests.ShouldBe(requests);
        _transport.WorkRequests.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeSourceRevalidatesReplacementAfterSchemaAwait(bool replaceStore)
    {
        var (paths, connection, _) = await RelationshipWorkspaceAsync();
        var capture = (await ReadSource(paths)).Value;
        _transport.BeforeProjectMetadata = async () =>
        {
            if (replaceStore)
            {
                var markerPath = Path.Combine(paths.TwigDir, CoreWorkspaceFactory.FileName);
                var marker = JsonSerializer.Deserialize(await File.ReadAllTextAsync(markerPath),
                    CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument)!;
                var database = Path.Combine(paths.TwigDir, "replacement.db");
                var replacement = (await SqliteStore.CreateAsync(database)).Value;
                (await replacement.PinWorkspaceAsync(connection)).IsSuccess.ShouldBeTrue();
                await File.WriteAllTextAsync(markerPath, JsonSerializer.Serialize(marker with
                {
                    DatabasePath = database, DatabaseInstance = replacement.InstanceId,
                }, CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument));
            }
            else
            {
                var config = await TwigConfiguration.LoadSplitAsync(paths);
                var origin = await _bindings.ResolveAsync(config, paths);
                SwapSelection(config, origin.Binding.BindingId);
            }
        };
        var result = await ReadSource(paths, capture.Source, schema: true);
        result.IsSuccess.ShouldBeFalse();
        _transport.WorkRequests.ShouldBe(0);
        using var released = ConnectionOperationGate.Acquire(paths.RepoRoot, exclusive: true);
    }

    [Fact]
    public async Task NativeSourceClosesSnapshotTransactionBeforeHttpAndReleasesGate()
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        var capture = (await ReadSource(paths)).Value;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _transport.BeforeProjectMetadata = async () =>
        {
            entered.SetResult();
            await resume.Task.WaitAsync(timeout.Token);
        };
        var reading = ReadSource(paths, capture.Source, schema: true, timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        var queued = ReadSource(paths, capture.Source, ct: timeout.Token);
        try
        {
            queued.IsCompleted.ShouldBeFalse("an independent request must wait, not inherit the reader's ambient gate");
            // An independent writer bypasses the native gate to prove no SQLite read transaction spans HTTP.
            (await store.CommitAsync(connection, 0, new(1),
                timeout.Token)).IsSuccess.ShouldBeTrue();
            (await UserBenchStore.ForRegistry(_bindings.RegistryPath).SaveAsync(new(Guid.NewGuid(), "Later", []),
                0, timeout.Token)).IsSuccess.ShouldBeTrue();
            var marker = JsonSerializer.Deserialize(await File.ReadAllTextAsync(Path.Combine(paths.TwigDir, CoreWorkspaceFactory.FileName)),
                CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument)!;
            foreach (var databasePath in new[] { marker.DatabasePath, Path.Combine(Path.GetDirectoryName(_bindings.RegistryPath)!, "benches.db") })
            {
                using var database = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1,
                }.ToString());
                await database.OpenAsync(timeout.Token);
                using var checkpoint = database.CreateCommand();
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var checkpointResult = await checkpoint.ExecuteReaderAsync(timeout.Token);
                (await checkpointResult.ReadAsync(timeout.Token)).ShouldBeTrue();
                checkpointResult.GetInt32(0).ShouldBe(0, "a live pre-HTTP read transaction would prevent the WAL checkpoint");
            }
        }
        finally { resume.TrySetResult(); }
        var observed = await reading;
        observed.IsSuccess.ShouldBeTrue(observed.IsSuccess ? "" : observed.Error.Message);
        observed.Value.Snapshot.Version.ShouldBe(0);
        observed.Value.Snapshot.Benches.ShouldBeEmpty();
        var next = await queued.WaitAsync(timeout.Token);
        next.IsSuccess.ShouldBeTrue(next.IsSuccess ? "" : next.Error.Message);
        var reread = next.Value;
        reread.Source.ShouldBe(capture.Source, "ordinary cache versions are not source identities");
        reread.Snapshot.Version.ShouldBe(1);
        reread.Snapshot.Benches.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(400)]
    [InlineData(0)]
    public async Task NativeSourceSchemaFailureNeverFallsBackToCachedContent(int status)
    {
        var (paths, _, _) = await RelationshipWorkspaceAsync();
        _transport.FailSchema = status != 0;
        if (status == 0) _transport.ObservedPrincipalOverride = Sibling;
        _transport.SchemaFailureStatus = (System.Net.HttpStatusCode)status;
        var handles = _transport.SourceHandlesDisposed;
        var failed = await ReadSource(paths, schema: true);
        failed.IsSuccess.ShouldBeFalse();
        if (status is 401 or 403) failed.Error.Evidence.ShouldContain("http:" + status);
        _transport.SourceHandlesDisposed.ShouldBe(handles + 1);
        _transport.WorkRequests.ShouldBe(0);
        using var released = ConnectionOperationGate.Acquire(paths.RepoRoot, exclusive: true);
    }

    [Fact]
    public async Task NativeSourceCancellationDisposesResourcesAndReleasesGate()
    {
        var (paths, _, _) = await RelationshipWorkspaceAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        _transport.BeforeProjectMetadata = async () =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, cancellation.Token);
        };
        var handles = _transport.SourceHandlesDisposed;
        var reading = ReadSource(paths, schema: true, ct: cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(async () => await reading);
        _transport.SourceHandlesDisposed.ShouldBe(handles + 1);
        using var released = ConnectionOperationGate.Acquire(paths.RepoRoot, exclusive: true);
    }

    [Fact]
    public async Task NativeSourceMissingLegacyOrNoncanonicalRootsHaveNoInitializationEffects()
    {
        foreach (var legacy in new[] { false, true })
        {
            var root = Path.Combine(_temp, legacy ? "legacy-source" : "missing-source");
            Directory.CreateDirectory(root);
            if (legacy)
            {
                Directory.CreateDirectory(Path.Combine(root, ".twig"));
                await File.WriteAllTextAsync(Path.Combine(root, ".twig", "twig.db"), "preserve legacy bytes");
            }
            var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            (await NativeSourceReader.ReadAsync(root)).IsSuccess.ShouldBeFalse();
            Directory.GetFiles(root, "*", SearchOption.AllDirectories).ShouldBe(before);
            if (!legacy) Directory.Exists(Path.Combine(root, ".twig")).ShouldBeFalse();
            else (await File.ReadAllTextAsync(before.Single())).ShouldBe("preserve legacy bytes");
        }
        (await NativeSourceReader.ReadAsync(".")).Error.Code.ShouldBe(ErrorCode.InvalidInput);
        _transport.TotalRequests.ShouldBe(0);
    }

    [Fact]
    public async Task WorkspaceAdmissionPlanStatusWaitsForBenchRead()
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        var capture = (await ReadSource(paths)).Value;
        var key = ItemKey.Remote(connection.Provider, connection.ResourceScope, "42");
        var snapshot = (await store.ReadAsync(connection, default)).Value;
        var plan = new Plan(connection, "fixture-schema", snapshot.Version,
            [new("fixture", OpKind.Batch, key, new Revision(key, "1"),
                FieldValues.Empty.Set("System.Title", FieldValue.String("Fixture title")))]);
        (await store.CommitAsync(connection, snapshot.Version,
            new StoreSnapshot(snapshot.Version + 1, snapshot.Items, snapshot.Relationships, snapshot.RetainedItems,
                [plan], [JournalEntry.Planned(plan.Digest, 0)], snapshot.Mappings, snapshot.Benches),
            default)).IsSuccess.ShouldBeTrue();
        var file = Path.Combine(paths.TwigDir, "contention-plan.json");
        await File.WriteAllBytesAsync(file, global::Twig.Core.Core.PlanBytes(plan));
        using var stderr = new StringWriter();
        using var stdout = new StringWriter();
        var originalError = Console.Error;
        var originalOut = Console.Out;
        Console.SetError(stderr);
        Console.SetOut(stdout);
        try
        {
            int Status() => RunCoreLink(paths, ["plan", "status", "--file", file, "-o", "minimal"]);
            Status().ShouldBe(0, $"stderr: {stderr}; stdout: {stdout}");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _transport.BeforeProjectMetadata = async () =>
            {
                entered.SetResult();
                await resume.Task.WaitAsync(timeout.Token);
            };
            var bench = ReadSource(paths, capture.Source, schema: true, timeout.Token);
            Task<int>? status = null;
            try
            {
                await entered.Task.WaitAsync(timeout.Token);
                var sharing = Should.Throw<IOException>(() => new FileStream(
                    Path.Combine(paths.TwigDir, "binding-operation.lock"),
                    FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
                status = Task.Run(Status, timeout.Token);
                var completed = await Task.WhenAny(status, Task.Delay(250, timeout.Token));
                if (completed == status)
                    (await status).ShouldBe(0, $"Overlapped status stderr: {stderr}; lease probe HRESULT: 0x{sharing.HResult:X8}");
                status.IsCompleted.ShouldBeFalse("status must not pass the Bench lease");
            }
            finally
            {
                resume.TrySetResult();
                await bench.WaitAsync(timeout.Token);
                if (status is not null) await status.WaitAsync(timeout.Token);
            }
            (await status!).ShouldBe(0, stderr.ToString());
        }
        finally { Console.SetError(originalError); Console.SetOut(originalOut); }
    }

    [Theory]
    [InlineData("short-hold")]
    [InlineData("timeout")]
    [InlineData("cancelled")]
    [InlineData("io-failure")]
    [InlineData("lost-acknowledgement")]
    public async Task WorkspaceAdmissionSeedPublishPreservesAttemptBoundary(string outcome)
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        string[] args = ["seed", "publish", "--all"];
        var services = new ServiceCollection();
        services.AddSingleton<IConnectionBindingService>(_bindings);
        services.AddSingleton(new CoreTransportOverride(_transport.NewHandle));
        services.AddTwigWorkspaceServices(paths.StartDir, args);
        using var runtime = services.BuildServiceProvider();
        var adapter = runtime.GetRequiredService<CoreCommandAdapter>();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var originalError = Console.Error;
        var originalOut = Console.Out;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            RunCoreLink(paths, ["seed", "new", "--title", "Fixture publication", "--type", "Task", "--no-parent", "-o", "json"])
                .ShouldBe(0, stderr.ToString());
            using var seedOutput = JsonDocument.Parse(stdout.ToString());
            var alias = seedOutput.RootElement.GetProperty("id").GetInt32();
            var before = (await store.ReadAsync(connection, default)).Value;
            var requests = _transport.TotalRequests;
            var lockPath = Path.Combine(paths.TwigDir, "binding-operation.lock");
            using var cancellation = new CancellationTokenSource();
            Task<int> Publish() => adapter.SeedPublishAsync(alias, false, false, false, null, null, "human", cancellation.Token);

            if (outcome == "io-failure")
            {
                File.Delete(lockPath);
                Directory.CreateDirectory(lockPath);
                var failed = Publish();
                failed.IsCompleted.ShouldBeTrue("an invalid lease path must not enter the retry delay");
                (await failed).ShouldBe(1);
                stderr.ToString().ShouldContain("Publication did not start: unable to open the workspace lease");
                stderr.ToString().ShouldNotContain("binding-operation-active");
            }
            else
            {
                using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (outcome == "lost-acknowledgement")
                    _transport.AfterCommit = () => throw new IOException("Fixture lost the create acknowledgement");
                var publishing = Publish();
                publishing.IsCompleted.ShouldBeFalse("publication must wait before accessing provider or journal");
                _transport.TotalRequests.ShouldBe(requests);
                if (outcome is "short-hold" or "lost-acknowledgement") held.Dispose();
                if (outcome == "cancelled") cancellation.Cancel();
                (await publishing.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(outcome == "short-hold" ? 0 : 1,
                    stderr.ToString());
            }

            var after = (await store.ReadAsync(connection, default)).Value;
            if (outcome == "short-hold")
            {
                _transport.PostCount.ShouldBe(1);
                after.Journal.ShouldHaveSingleItem().Status.ShouldBe(OpStatus.Verified);
                after.Mappings.ShouldHaveSingleItem().Local.ShouldBe(before.RetainedItems.Single().Key);
            }
            else if (outcome == "lost-acknowledgement")
            {
                var original = after.Journal.ShouldHaveSingleItem();
                original.Status.ShouldBe(OpStatus.Indeterminate);
                original.Attempt.ShouldNotBe(Guid.Empty);
                after.Mappings.ShouldBeEmpty();
                (await Publish()).ShouldBe(1, stderr.ToString());
                _transport.PostCount.ShouldBe(1);
                var retained = (await store.ReadAsync(connection, default)).Value.Journal.ShouldHaveSingleItem();
                (retained.Digest, retained.Attempt, retained.Status).ShouldBe((original.Digest, original.Attempt, original.Status));
            }
            else
            {
                if (outcome != "io-failure")
                    stderr.ToString().ShouldContain(outcome == "timeout"
                        ? "Publication did not start: binding-operation-active: timed out"
                        : "Publication did not start: cancelled");
                _transport.TotalRequests.ShouldBe(requests);
                _transport.PostCount.ShouldBe(0);
                after.Version.ShouldBe(before.Version);
                after.Journal.ShouldBeEmpty();
                after.Mappings.ShouldBeEmpty();
            }
        }
        finally { Console.SetError(originalError); Console.SetOut(originalOut); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeedPreviewExportsExactPlanForScopedApply(bool rejectFirst)
    {
        var (paths, connection, store) = await RelationshipWorkspaceAsync();
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            JsonElement Run(int expected, params string[] args)
            {
                stdout.GetStringBuilder().Clear();
                stderr.GetStringBuilder().Clear();
                RunCoreLink(paths, args).ShouldBe(expected, stderr.ToString());
                using var json = JsonDocument.Parse((expected == 0 ? stdout : stderr).ToString());
                return json.RootElement.Clone();
            }
            string Seed(string title) => Run(0, "seed", "new", "--title", title, "--type", "Task", "--no-parent", "-o", "json")
                .GetProperty("id").GetRawText();
            var selected = Seed("Selected fixture");
            Seed("Unselected fixture");
            Run(2, "seed", "publish", selected, "-o", "json");
            var preview = Run(0, "seed", "publish", selected, "--dry-run", "-o", "json");
            var digest = preview.GetProperty("digest").GetString()!;
            var planFile = Path.Combine(paths.TwigDir, "exported-plan.json");
            await File.WriteAllTextAsync(planFile, preview.GetProperty("canonicalPlan").GetString()!);
            var parsed = (await CorePlanFiles.ReadAsync(paths.RepoRoot, planFile, default)).Value;
            parsed.Digest.ShouldBe(digest);
            var item = parsed.Operations.ShouldHaveSingleItem().Item;
            _transport.PostCount.ShouldBe(0);
            Guid failedAttempt = default;
            if (rejectFirst)
            {
                _transport.RejectNextCreate = true;
                var args = new[] { "plan", "apply", "--file", planFile, "-o", "json" };
                RunCoreLink(paths, args).ShouldBe(1);
                var failed = (await store.ReadAsync(connection, default)).Value;
                var rejected = failed.Journal.Single(row => row.Digest == digest);
                rejected.Status.ShouldBe(OpStatus.Failed);
                failedAttempt = rejected.Attempt;
                failed.Mappings.ShouldBeEmpty();
                RunCoreLink(paths, args).ShouldBe(1);
                _transport.PostCount.ShouldBe(1);
                var fresh = Run(0, "seed", "publish", selected, "--dry-run", "-o", "json");
                fresh.GetProperty("digest").GetString().ShouldNotBe(digest);
                await File.WriteAllTextAsync(planFile, fresh.GetProperty("canonicalPlan").GetString()!);
                var freshPlan = (await CorePlanFiles.ReadAsync(paths.RepoRoot, planFile, default)).Value;
                freshPlan.Operations.ShouldHaveSingleItem().Item.ShouldBe(item);
            }
            var result = Run(0, "plan", "apply", "--file", planFile, "-o", "json");
            result.GetProperty("verified").GetBoolean().ShouldBeTrue();
            _transport.PostCount.ShouldBe(rejectFirst ? 2 : 1);
            var after = (await store.ReadAsync(connection, default)).Value;
            if (rejectFirst)
            {
                var original = after.Journal.Single(row => row.Digest == digest);
                original.Attempt.ShouldBe(failedAttempt);
                original.Status.ShouldBe(OpStatus.Failed);
            }
            after.Mappings.ShouldHaveSingleItem().Local.ShouldBe(item);
            after.RetainedItems.ShouldHaveSingleItem().Key.ShouldNotBe(item);
        }
        finally { Console.SetOut(originalOut); Console.SetError(originalError); }
    }

    private Task<Result<NativeSourceObservation>> ReadSource(TwigPaths paths, NativeSourceStamp? expected = null,
        bool schema = false, CancellationToken ct = default)
        => NativeSourceReader.ReadAsync(paths.RepoRoot, expected, schema, services =>
        {
            services.AddSingleton<IConnectionBindingService>(_bindings);
            services.AddSingleton(new CoreTransportOverride(_transport.NewHandle));
        }, ct);

    private Task<Result<NativeSourceObservation>> ReadSourceOnline(TwigPaths paths, NativeSourceStamp expected,
        CancellationToken ct = default)
        => NativeSourceReader.ReadOnlineAsync(paths.RepoRoot, expected, services =>
        {
            services.AddSingleton<IConnectionBindingService>(_bindings);
            services.AddSingleton(new CoreTransportOverride(_transport.NewHandle));
        }, ct);
}
