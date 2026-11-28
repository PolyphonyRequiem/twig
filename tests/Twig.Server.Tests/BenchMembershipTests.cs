using System.Collections.Immutable;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Twig.Core;
using Twig.Infrastructure;
using Twig.Infrastructure.Auth;
using Twig.Infrastructure.Config;
using Twig.Infrastructure.Services;
using Twig.Providers.Native;
using Twig.Server.Definitions;
using Xunit;
using Membership = Twig.Server.Definitions.BenchMembership;

namespace Twig.Server.Tests;

public sealed class BenchMembershipTests
{
    [Fact]
    public async Task ExclusionsWinAcrossPagesAndWorkspaceExclusionsDoNotChangeTheDefinition()
    {
        var fixture = new Fixture(
            ("exclude", "saved-query", "66e63489-9de8-4eca-94a4-a7268995334c"),
            ("include", "all", null));
        fixture.ReadPage = (_, selector, cursor) => selector switch
        {
            BenchSelector.SavedQuery => Page(null, 2),
            BenchSelector.All when cursor is null => Page("next", 1, 2),
            BenchSelector.All when cursor == "next" => Page(null, 3, 4),
            BenchSelector.Pin { NativeId: "3" } => Page(null, 3),
            _ => throw new InvalidOperationException("Unexpected selector or cursor.")
        };
        var workspace = ImmutableArray.Create(fixture.Rule("exclude", "pin", "3"));

        var filtered = await fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, workspace, default);
        var unfiltered = await fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default);

        filtered.ShouldBeOfType<Membership.Current>().Members.ShouldBe([Key(1), Key(4)]);
        unfiltered.ShouldBeOfType<Membership.Current>().Members.ShouldBe([Key(1), Key(3), Key(4)]);
    }

    [Fact]
    public async Task WithdrawnItemAccessRefusesMembershipEvenWhileTheConnectionRemainsAuthorized()
    {
        var fixture = new Fixture(("include", "pin", "1"));
        fixture.ReadPage = (_, _, _) => Page(null, 1);
        fixture.ValidateItems = _ => Result<bool>.Fail(ErrorCode.PolicyViolation, "private provider detail");

        var result = await fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default);

        result.ShouldBe(new Membership.Refused(BenchFailure.Denied));
    }

    [Fact]
    public async Task WithdrawnSavedQueryAccessRefusesMembershipEvenWhenItsItemsAreStillReadable()
    {
        var fixture = new Fixture(("include", "saved-query", "66e63489-9de8-4eca-94a4-a7268995334c"));
        var reads = 0;
        fixture.ReadPage = (_, _, _) => ++reads == 1
            ? Page(null, 1)
            : Result<QueryPage>.Fail(ErrorCode.PolicyViolation, "private query");

        var result = await fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default);

        result.ShouldBe(new Membership.Refused(BenchFailure.Denied));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithdrawalWhileRefreshingTheDefinitionPreventsRelease(bool savedQuery)
    {
        var fixture = savedQuery
            ? new Fixture(("include", "saved-query", "66e63489-9de8-4eca-94a4-a7268995334c"))
            : new Fixture(("include", "pin", "1"));
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var definitionReads = 0;
        var denied = Result<bool>.Fail(ErrorCode.PolicyViolation, "withdrawn item");
        fixture.BeforeDefinitionReadAsync = async () =>
        {
            if (++definitionReads != 2) return;
            refresh.SetResult();
            await release.Task;
        };
        fixture.ReadPage = (_, _, _) => Page(null, 1);
        var evaluation = fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default);
        await refresh.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (savedQuery)
            fixture.ReadPage = (_, _, _) => Result<QueryPage>.Fail(ErrorCode.PolicyViolation, "withdrawn saved query");
        else
            fixture.ValidateItems = _ => denied;
        release.SetResult();

        (await evaluation).ShouldBe(new Membership.Refused(BenchFailure.Denied));
    }

    [Theory]
    [InlineData(true, "NotFound")]
    [InlineData(false, "Changed")]
    public async Task DefinitionChangesDuringFinalItemValidationPreventRelease(bool withdrawn, string reason)
    {
        var fixture = new Fixture(("include", "pin", "1"));
        fixture.ReadPage = (_, _, _) => Page(null, 1);
        fixture.ValidateItems = _ =>
        {
            fixture.Definition = withdrawn
                ? Result<BenchDefinition>.Fail(ErrorCode.NotFound, "definition withdrawn")
                : Result<BenchDefinition>.Ok(fixture.Definition.Value with { Revision = "rev2" });
            return Result<bool>.Ok(true);
        };

        var result = await fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default);

        result.ShouldBeOfType<Membership.Refused>().Reason.ToString().ShouldBe(reason);
    }

    [Fact]
    public async Task AnAsyncOnlyAuthorityCanServeDefinitionsButCannotReleaseMembership()
    {
        var fixture = new Fixture(("include", "pin", "1"));
        fixture.ReadPage = (_, _, _) => Page(null, 1);
        var resolver = new BenchResolver(new AsyncOnlyDefinitionSource(fixture), fixture);

        (await resolver.ReadDefinitionAsync(fixture.Actor, fixture.Key, default)).ShouldBeOfType<BenchDefinitionRead.Current>();
        (await resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default))
            .ShouldBe(new Membership.Refused(BenchFailure.Unavailable));
    }

    [Theory]
    [InlineData("no-route", "Unresolved")]
    [InlineData("ambiguous", "Ambiguous")]
    [InlineData("denied-binding", "Denied")]
    [InlineData("failed-binding", "Unavailable")]
    [InlineData("bound", "Current")]
    public async Task RoutingUsesOneAdmittedConnectionWithoutFallback(string scenario, string expected)
    {
        var fixture = new Fixture(("include", "pin", "1"));
        var bound = fixture.Routes.Eligible[0];
        var other = AnotherRoute();
        fixture.Routes = scenario switch
        {
            "no-route" => new(null, []),
            "ambiguous" => new(null, [bound, other]),
            "denied-binding" => new(bound.Connection, [other]),
            _ => new(bound.Connection, [bound, other])
        };
        fixture.Authorize = connection => connection != bound.Connection
            ? throw new ShouldAssertException("A bound read must not fall back.")
            : scenario == "failed-binding" ? Result<bool>.Fail(ErrorCode.Unavailable, "provider down") : Result<bool>.Ok(true);
        fixture.ReadPage = (connection, _, _) => connection == bound.Connection
            ? Page(null, 1) : throw new ShouldAssertException("Read through the wrong connection.");

        var result = await fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default);

        if (expected == "Current") result.ShouldBeOfType<Membership.Current>().Members.ShouldBe([Key(1)]);
        else result.ShouldBeOfType<Membership.Refused>().Reason.ToString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("sole-became-ambiguous", "Changed")]
    [InlineData("sole-vanished", "Changed")]
    [InlineData("explicit-binding-changed", "Changed")]
    [InlineData("binding-mode-changed", "Changed")]
    [InlineData("connection-admission-changed", "Changed")]
    [InlineData("access-denied", "Denied")]
    [InlineData("definition-revised", "Changed")]
    [InlineData("definition-withdrawn", "NotFound")]
    public async Task ChangesDuringCaptureNeverReleasePreviouslyObservedMembership(string change, string expected)
    {
        var fixture = new Fixture(("include", "pin", "1"));
        var current = fixture.Routes.Eligible[0];
        var other = AnotherRoute();
        if (change == "explicit-binding-changed")
            fixture.Routes = new(current.Connection, [current, other]);
        fixture.ReadPage = (_, _, _) =>
        {
            switch (change)
            {
                case "sole-became-ambiguous": fixture.Routes = new(null, [current, other]); break;
                case "sole-vanished": fixture.Routes = new(null, []); break;
                case "explicit-binding-changed": fixture.Routes = new(other.Connection, [current, other]); break;
                case "binding-mode-changed": fixture.Routes = new(current.Connection, [current]); break;
                case "connection-admission-changed": fixture.Routes = new(null, [current with { AdmissionRevision = "new" }]); break;
                case "access-denied": fixture.Authorize = _ => Result<bool>.Ok(false); break;
                case "definition-revised": fixture.Definition = Result<BenchDefinition>.Ok(fixture.Definition.Value with { Revision = "new" }); break;
                case "definition-withdrawn": fixture.Definition = Result<BenchDefinition>.Fail(ErrorCode.NotFound, "hidden"); break;
                default: throw new InvalidOperationException("Unexpected scenario.");
            }
            return Page(null, 1);
        };

        var result = await fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default);

        result.ShouldBeOfType<Membership.Refused>().Reason.ToString().ShouldBe(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnIncompleteAdditionOrSubtractionNeverReturnsPartialMembership(bool incompleteAddition)
    {
        var fixture = new Fixture(("include", "all", null), ("exclude", "pin", "2"));
        fixture.ReadPage = (_, selector, _) => incompleteAddition == (selector is BenchSelector.All)
            ? Result<QueryPage>.Ok(new([], [], null, false))
            : selector is BenchSelector.All ? Page(null, 1, 2) : Page(null, 2);

        var result = await fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default);

        result.ShouldBe(new Membership.Refused(BenchFailure.Incomplete));
    }

    [Fact]
    public async Task CompletelyExcludedMembershipIsSuccessfulAndEmpty()
    {
        var fixture = new Fixture(("include", "all", null), ("exclude", "pin", "2"));
        fixture.ReadPage = (_, _, _) => Page(null, 2);

        var result = await fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default);

        result.ShouldBeOfType<Membership.Current>().Members.ShouldBeEmpty();
    }

    [Fact]
    public async Task ContradictoryPresenceEvidenceNeverReleasesMembership()
    {
        var fixture = new Fixture(("include", "all", null), ("exclude", "pin", "1"));
        fixture.ReadPage = (_, selector, _) => selector is BenchSelector.Pin ? Page(null) : Page(null, 1);

        var result = await fixture.Resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default);

        result.ShouldBe(new Membership.Refused(BenchFailure.Incomplete));
    }

    [Fact]
    public async Task LastKnownIsActorScopedExplicitAndStillRequiresCurrentProviderAccess()
    {
        var fixture = new Fixture(("include", "pin", "1"));
        var reads = 0;
        var permitted = true;
        var observedAt = DateTimeOffset.UtcNow;
        var cached = new CachedBenchDefinitionSource(fixture, (_, _) => permitted,
            TimeSpan.FromMinutes(5), new Clock(observedAt));
        var resolver = new BenchResolver(cached, fixture);
        (await resolver.ReadDefinitionAsync(fixture.Actor, fixture.Key, default)).ShouldBeOfType<BenchDefinitionRead.Current>();
        fixture.ReadPage = (_, _, _) => { reads++; return Page(null, 1); };
        fixture.Definition = Result<BenchDefinition>.Fail(ErrorCode.Unavailable, "offline");

        (await resolver.ReadDefinitionAsync(fixture.Actor, fixture.Key, default))
            .ShouldBeOfType<BenchDefinitionRead.LastKnown>().Observation.ObservedAt.ShouldBe(observedAt);
        (await resolver.ResolveAsync(fixture.Actor, fixture.Key, [], default))
            .ShouldBe(new Membership.Refused(BenchFailure.Unavailable));
        (await resolver.ResolveLastKnownAsync(Guid.NewGuid(), fixture.Key, "rev1", [], default))
            .ShouldBe(new Membership.Refused(BenchFailure.Unavailable));
        reads.ShouldBe(0);

        var explicitlyEvaluated = (await resolver.ResolveLastKnownAsync(fixture.Actor, fixture.Key, "rev1", [], default))
            .ShouldBeOfType<Membership.LastKnown>();
        explicitlyEvaluated.Revision.ShouldBe("rev1");
        explicitlyEvaluated.ObservedAt.ShouldBe(observedAt);
        explicitlyEvaluated.Members.ShouldBe([Key(1)]);

        fixture.Authorize = _ => Result<bool>.Ok(false);
        (await resolver.ResolveLastKnownAsync(fixture.Actor, fixture.Key, "rev1", [], default))
            .ShouldBe(new Membership.Refused(BenchFailure.Denied));
        fixture.Authorize = _ => Result<bool>.Ok(true);
        fixture.ValidateItems = _ =>
        {
            permitted = false;
            return Result<bool>.Ok(true);
        };
        (await resolver.ResolveLastKnownAsync(fixture.Actor, fixture.Key, "rev1", [], default))
            .ShouldBe(new Membership.Refused(BenchFailure.Unavailable));
        (await resolver.ReadDefinitionAsync(fixture.Actor, fixture.Key, default))
            .ShouldBe(new BenchDefinitionRead.Refused(BenchFailure.Unavailable));
    }

    [Theory]
    [InlineData(false, "Denied")]
    [InlineData(true, "NotFound")]
    public async Task AuthorityDenialOrDeletionNeverFallsBackAndRetiresTheOldObservation(bool missing, string expected)
    {
        var fixture = new Fixture(("include", "pin", "1"));
        var cache = new CachedBenchDefinitionSource(fixture, (_, _) => true,
            TimeSpan.FromMinutes(5), TimeProvider.System);
        var resolver = new BenchResolver(cache, fixture);
        (await resolver.ReadDefinitionAsync(fixture.Actor, fixture.Key, default)).ShouldBeOfType<BenchDefinitionRead.Current>();
        fixture.ReadPage = (_, _, _) => throw new ShouldAssertException("Withdrawn definition must not reach a provider.");
        fixture.Definition = Result<BenchDefinition>.Fail(missing ? ErrorCode.NotFound : ErrorCode.PolicyViolation, "hidden");

        (await resolver.ResolveLastKnownAsync(fixture.Actor, fixture.Key, "rev1", [], default))
            .ShouldBeOfType<Membership.Refused>().Reason.ToString().ShouldBe(expected);
        fixture.Definition = Result<BenchDefinition>.Fail(ErrorCode.Unavailable, "offline");
        (await resolver.ReadDefinitionAsync(fixture.Actor, fixture.Key, default))
            .ShouldBe(new BenchDefinitionRead.Refused(BenchFailure.Unavailable));
    }

    [Theory]
    [InlineData("stable")]
    [InlineData("binding-replaced")]
    [InlineData("sole-became-ambiguous")]
    [InlineData("sole-became-explicit")]
    [InlineData("sqlite-definition-revised")]
    public async Task LocalOwnerReadsOnlyThroughTheUnchangedSelectedRoute(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), $"twig-membership-{Guid.NewGuid():N}");
        var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var home = Path.Combine(root, "home");
        try
        {
            using (var git = Process.Start(new ProcessStartInfo("git")
            { WorkingDirectory = work, UseShellExecute = false, ArgumentList = { "init", "--quiet" } }))
            {
                git.ShouldNotBeNull();
                await git.WaitForExitAsync();
                git.ExitCode.ShouldBe(0);
            }
            var bindings = new ConnectionBindingService(home);
            var metadata = Directory.CreateDirectory(Path.Combine(work, ".twig")).FullName;
            var configuration = new TwigConfiguration { Provider = "twig", NativeDatabase = "membership" };
            var paths = TwigPaths.BuildPaths(metadata, configuration, work);
            var initialized = await new CoreNativeWorkspaceHost(paths, bindings, configuration.NativeDatabase)
                .InitializeAsync(Path.Combine(metadata, "core.db"), default, effects: null);
            initialized.IsSuccess.ShouldBeTrue(initialized.IsSuccess ? "" : initialized.Error.Message);
            var inventory = (await NativeCoreExecution.InventoryAsync(bindings.RegistryPath)).Value;
            (await NativeCoreExecution.ActivateAsync(bindings.RegistryPath, inventory, inventory.Digest,
                completeInventoryConfirmed: true, oldProcessesQuiesced: true)).IsSuccess.ShouldBeTrue();
            var services = new ServiceCollection();
            services.AddSingleton<IConnectionBindingService>(bindings);
            services.AddCoreWorkspaceServices(configuration, paths);
            using var runtime = services.BuildServiceProvider();
            var factory = runtime.GetRequiredService<CoreWorkspaceFactory>();
            using var handle = (await factory.OpenAsync(default)).Value;
            var seed = (await handle.Workspace.StageSeedAsync(NativeProvider.ItemType, FieldValues.Empty
                .Set(NativeProvider.Title, FieldValue.String("Disposable fixture"))
                .Set(NativeProvider.StateField, FieldValue.String("Open")), default)).Value;
            var preview = (await handle.Workspace.PreviewDraftAsync(seed.Key, default)).Value;
            (await handle.Workspace.SaveDraftAsync(preview, default)).Value.EffectsVerified.ShouldBeTrue();
            var before = (await handle.Workspace.SnapshotAsync(default)).Value;
            var item = before.Mappings.Single().Remote;

            var actor = Guid.NewGuid();
            var viewer = Guid.NewGuid();
            var authority = new BenchDefinitionStore(Path.Combine(root, "definitions.db"), Guid.NewGuid());
            var selector = BenchRule.Parse(new("include", "twig", handle.Source.Connection.ResourceScope, "all", null));
            var definition = authority.Create(actor, new("Example", [selector]), [new(viewer, false)]);
            var key = new BenchKey(definition.Authority, definition.Id);
            var admitted = new CoreBenchConnection(handle.Source, factory);
            var connection = admitted.Source.Connection;
            var otherConnection = new Connection(connection.Provider, connection.ResourceScope, "other", "other");
            var other = admitted with { Source = admitted.Source with { Connection = otherConnection } };
            var initial = new CoreBenchAdmissions(scenario == "binding-replaced" ? connection : null, [admitted]);
            var changed = scenario switch
            {
                "stable" or "sqlite-definition-revised" => initial,
                "binding-replaced" => new(otherConnection, [admitted, other]),
                "sole-became-ambiguous" => new(null, [admitted, other]),
                "sole-became-explicit" => new(connection, [admitted]),
                _ => throw new InvalidOperationException("Unexpected scenario.")
            };
            var live = initial;
            var realProvider = new CoreBenchMembershipProvider((requestActor, resource, _) => Task.FromResult(
                Result<CoreBenchAdmissions>.Ok(requestActor == actor && resource == selector.Resource ? live : new(null, []))));
            var resolver = new BenchResolver(new LocalBenchDefinitionSource(authority),
                new ProviderProbe(realProvider, () => live = changed, () => live = initial, () =>
                {
                    if (scenario == "sqlite-definition-revised")
                        authority.Edit(actor, definition.Id, definition.Revision, new("Changed", [selector])).IsSuccess.ShouldBeTrue();
                }));

            var resolved = await resolver.ResolveAsync(actor, key, [], default);
            if (scenario == "stable") resolved.ShouldBeOfType<Membership.Current>().Members.ShouldBe([item]);
            else resolved.ShouldBe(new Membership.Refused(BenchFailure.Changed));
            (await resolver.ReadDefinitionAsync(viewer, key, default)).ShouldBeOfType<BenchDefinitionRead.Current>();
            (await resolver.ResolveAsync(viewer, key, [], default))
                .ShouldBe(new Membership.Refused(BenchFailure.Unresolved));
            (await handle.Workspace.SnapshotAsync(default)).Value.Version.ShouldBe(before.Version);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static readonly BenchResource Resource = new("ado", "1518de50-1c8b-48cf-af9d-cacbea71844a");
    private static BenchRoute AnotherRoute() => new(new(new(Resource.Provider), Resource.Scope, "other", "other"), "admission2");
    private static ItemKey Key(int id) => ItemKey.Remote(new(Resource.Provider), Resource.Scope, id.ToString());
    private static Result<QueryPage> Page(string? cursor, params int[] ids) =>
        Result<QueryPage>.Ok(new([.. ids.Select(id =>
        {
            var key = Key(id);
            return new WorkItem(key, "Example", FieldValues.Empty, new Revision(key, "r1"));
        })], [], cursor, cursor is null));

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class AsyncOnlyDefinitionSource(IBenchDefinitionSource source) : IBenchDefinitionSource
    {
        public Task<Result<BenchDefinition>> ReadAsync(Guid actor, BenchKey key, CancellationToken ct) =>
            source.ReadAsync(actor, key, ct);
        public Task<BenchKnownDefinition?> ReadPermittedLastKnownAsync(Guid actor, BenchKey key, CancellationToken ct) =>
            source.ReadPermittedLastKnownAsync(actor, key, ct);
    }

    private sealed class ProviderProbe(IBenchMembershipProvider provider, Action change, Action restore, Action validate)
        : IBenchMembershipProvider
    {
        public Task<Result<BenchRoutes>> RoutesAsync(Guid actor, BenchResource resource, CancellationToken ct) =>
            provider.RoutesAsync(actor, resource, ct);
        public Task<Result<bool>> AuthorizeAsync(Guid actor, SelectedBenchRoute route, CancellationToken ct) =>
            provider.AuthorizeAsync(actor, route, ct);
        public Task<Result<bool>> ValidateItemsAsync(Guid actor, SelectedBenchRoute route, ImmutableArray<ItemKey> keys, CancellationToken ct)
        {
            validate();
            return provider.ValidateItemsAsync(actor, route, keys, ct);
        }
        public async Task<Result<QueryPage>> ReadAsync(Guid actor, SelectedBenchRoute route, BenchSelector selector,
            string? continuation, CancellationToken ct)
        {
            change();
            try { return await provider.ReadAsync(actor, route, selector, continuation, ct); }
            finally { restore(); }
        }
    }

    private sealed class Fixture : IBenchDefinitionSource, IBenchMembershipProvider
    {
        internal Fixture(params (string Effect, string Kind, string? Target)[] rules)
        {
            var definition = new BenchDefinition(Key.Authority, Key.Id, Actor, "rev1",
                new("Bench", [.. rules.Select(rule => Rule(rule.Effect, rule.Kind, rule.Target))]));
            Definition = Result<BenchDefinition>.Ok(definition);
            Routes = new BenchRoutes(null, [new(new(new(Resource.Provider), Resource.Scope, "destination", "identity"), "admission1")]);
            Resolver = new(this, this);
        }

        internal readonly Guid Actor = Guid.NewGuid();
        internal readonly BenchKey Key = new(Guid.NewGuid(), Guid.NewGuid());
        internal BenchResolver Resolver { get; }
        internal Result<BenchDefinition> Definition { get; set; }
        internal BenchRoutes Routes { get; set; }
        internal Func<Connection, BenchSelector, string?, Result<QueryPage>> ReadPage { get; set; } =
            (_, _, _) => Page(null);
        internal Func<ImmutableArray<ItemKey>, Result<bool>> ValidateItems { get; set; } = _ => Result<bool>.Ok(true);
        internal Func<Connection, Result<bool>> Authorize { get; set; } = _ => Result<bool>.Ok(true);
        internal Func<Task> BeforeDefinitionReadAsync { get; set; } = () => Task.CompletedTask;

        internal BenchRule Rule(string effect, string kind, string? target) =>
            BenchRule.Parse(new(effect, Resource.Provider, Resource.Scope, kind, target));

        public async Task<Result<BenchDefinition>> ReadAsync(Guid actor, BenchKey key, CancellationToken ct)
        {
            await BeforeDefinitionReadAsync();
            return Definition;
        }
        public Task<BenchKnownDefinition?> ReadPermittedLastKnownAsync(Guid actor, BenchKey key, CancellationToken ct) =>
            Task.FromResult<BenchKnownDefinition?>(null);
        public Result<string> ReadRevisionForRelease(Guid actor, BenchKey key, CancellationToken ct) => Definition.IsSuccess
            ? Result<string>.Ok(Definition.Value.Revision) : Result<string>.Fail(Definition.Error);
        public Task<Result<BenchRoutes>> RoutesAsync(Guid actor, BenchResource resource, CancellationToken ct) =>
            Task.FromResult(Result<BenchRoutes>.Ok(Routes));
        public Task<Result<bool>> AuthorizeAsync(Guid actor, SelectedBenchRoute route, CancellationToken ct) =>
            Task.FromResult(Authorize(route.Route.Connection));
        public Task<Result<QueryPage>> ReadAsync(Guid actor, SelectedBenchRoute route, BenchSelector selector,
            string? continuation, CancellationToken ct) => Task.FromResult(ReadPage(route.Route.Connection, selector, continuation));
        public Task<Result<bool>> ValidateItemsAsync(Guid actor, SelectedBenchRoute route, ImmutableArray<ItemKey> keys, CancellationToken ct) =>
            Task.FromResult(ValidateItems(keys));
    }
}
