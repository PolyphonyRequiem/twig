using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Twig.Core;
using Twig.Infrastructure.Auth;
using Twig.Infrastructure.Config;
using Twig.Infrastructure.Services;
using Twig.Providers.Native;
using Xunit;

namespace Twig.Cli.Tests.Commands;

public sealed partial class OwnerUpdateProcessTests(Xunit.Abstractions.ITestOutputHelper log)
{
    private sealed class QualificationFact : FactAttribute
    {
        public QualificationFact()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("TWIG_TEST_OWNER_CERT") is null)
                Skip = "Set TWIG_TEST_OWNER_CERT to an already trusted localhost certificate for real owner qualification.";
        }
    }

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task MatchedCliFreezesInputAndFindsOnlyTheOriginalSubmissionAfterRestart() => RunOwnerScenario(false);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task MatchedCliReadsAnExplicitItemWithoutABench() => RunOwnerScenario(false, typedRead: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task NativeDesktopOwnerAdmitsOnlyTheSelectedLocalWorkspace() => RunOwnerScenario(false, desktop: true);

    [Theory]
    [InlineData("ado")]
    [InlineData("github")]
    public void NativeDesktopRejectsRemoteWorkspaceBeforeOpeningProvider(string provider)
    {
        var root = Directory.CreateTempSubdirectory("twig-desktop-admission-");
        try
        {
            var twig = Directory.CreateDirectory(Path.Combine(root.FullName, "work", ".twig"));
            var marker = new CoreWorkspaceDocument(1, Path.Combine(twig.FullName, "core.db"), Guid.NewGuid(),
                new(new(provider), "scope", "destination", "actor"), "actor");
            File.WriteAllBytes(Path.Combine(twig.FullName, CoreWorkspaceFactory.FileName),
                JsonSerializer.SerializeToUtf8Bytes(marker, CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument));
            var selection = new OwnerFixtureSelection(root.FullName, Path.Combine(root.FullName, "home"), 0, "", "", true);
            Should.Throw<InvalidDataException>(() => selection.HoldNativeWorkspace()).Message.ShouldContain("local native");
            File.Exists(marker.DatabasePath).ShouldBeFalse();
        }
        finally { root.Delete(true); }
    }

    private sealed class CanvasQualificationFact : FactAttribute
    {
        public CanvasQualificationFact()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("TWIG_TEST_OWNER_CERT") is null
                || Environment.GetEnvironmentVariable("TWIG_TEST_CANVAS_CHECKOUT") is null)
                Skip = "Requires a trusted localhost certificate and a built, explicitly selected Canvas checkout.";
        }
    }

    [CanvasQualificationFact, SupportedOSPlatform("windows")]
    public Task RealCanvasProxyAndBrowserRecoverReleasedPrivateInput() => RunOwnerScenario(false, canvas: true);

    [CanvasQualificationFact, SupportedOSPlatform("windows")]
    public Task RealCanvasProxyAndBrowserAgreeWithDaemonMembership() => RunOwnerScenario(false, canvas: true, membership: true);

    [CanvasQualificationFact, SupportedOSPlatform("windows")]
    public Task RealCanvasShowsExhaustedAdoSubtreeWithCurrentWorkspaceExclusion()
        => RunOwnerScenario(false, canvas: true, remote: "ado");

    [CanvasQualificationFact, SupportedOSPlatform("windows")]
    public Task RealCanvasDistinguishesCompleteAndTruncatedGitHubQuery()
        => RunOwnerScenario(false, canvas: true, remote: "github");

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task LateProviderResponseCannotRestoreMembershipAfterOwnerSave() => RunOwnerScenario(false, remote: "ado", late: "save");
    [QualificationFact, SupportedOSPlatform("windows")]
    public Task LateProviderResponseCannotRestoreMembershipAfterOwnerDenial() => RunOwnerScenario(false, remote: "ado", late: "deny");
    [QualificationFact, SupportedOSPlatform("windows")]
    public Task LateProviderResponseCannotReplaceNewerObservation() => RunOwnerScenario(false, remote: "ado", late: "observe");

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task DisjointProviderAndLocalEditsSettleWhileOriginalAuthorityTransactionIsParked() => RunOwnerScenario(true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task DisjointAdoPatchAndLocalEditSettleBeforeParkedResponse() => RunOwnerScenario(true, remote: "ado");

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task DisjointGitHubMutationAndLocalEditSettleBeforeParkedResponse() => RunOwnerScenario(true, remote: "github");

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task AcknowledgedSeedReservesItsNewItemButLetsADisjointUpdateFinishBeforeReadback()
        => RunOwnerScenario(false, create: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task NativeCreateOwnerExitBeforeMirrorAcknowledgementRecoversTheOriginalAuthorityEffect()
        => RunOwnerScenario(false, create: true, reboot: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task StopBoundsNoncooperativeCreateDrainAndRestartRecoversOnlyOriginalEffect()
        => RunOwnerScenario(false, create: true, reboot: true, drain: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task MissingDestinationFenceForAnUnsettledCreateRefusesOwnerRestart()
        => RunOwnerScenario(false, create: true, reboot: true, missingClaim: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task AdoCreateKeepsItsParentQueuedWhileDisjointWorkCompletesBeforeReadback()
        => RunOwnerScenario(false, create: true, remote: "ado");

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task GitHubCreateIsPublishedOnceThroughTheMatchedDaemon()
        => RunOwnerScenario(false, create: true, remote: "github");

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task LaterLocalEditAfterDurableAcknowledgementSurvivesRestartAndConflictsWithOriginalDelivery()
        => RunOwnerScenario(false, deliveryConflict: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task ThreeReceiptCasLossesYieldOriginalPendingThenRestartOnlyDelivers() => RunOwnerScenario(false, casLosses: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task PendingReceiptSettlesOnTheSameBootWithoutAnotherSend() => RunOwnerScenario(false, casLosses: true, sameBootReceipt: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task ThreeBeginCasLossesResumeOnlyTheLocalReducerOnTheSameBoot() => RunOwnerScenario(false, casLosses: true, begin: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task OwnerChangeNeverResumesTheParkedPreDispatchReducer() => RunOwnerScenario(false, casLosses: true, begin: true, reboot: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task ChangedCaptureDuringRescheduledBeginRequiresReviewAndSendsNothing() => RunOwnerScenario(false, casLosses: true, begin: true, editPending: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task PlanCliAfterOwnerLossNeverConsumesAnUnadmittedCapture() => RunOwnerScenario(false, interruptedPlan: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task PlanCliSettlesOnlyTheAdmittedConvergedCaptureAndKeepsItsOriginalBenchPin()
        => RunOwnerScenario(false, interruptedPlan: true, admittedPlan: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task PlanCliDeliversVerifiedAdoSeedAndConvergedSiblingWithoutAnotherCreate()
        => RunOwnerScenario(false, remote: "ado", verifiedPlan: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task PlanCliDeliversVerifiedGitHubEditAndConvergedSiblingWithoutAnotherMutation()
        => RunOwnerScenario(false, remote: "github", verifiedPlan: true);

    [SupportedOSPlatform("windows")]
    private async Task RunOwnerScenario(bool concurrent, bool deliveryConflict = false, string? remote = null, bool casLosses = false,
        bool begin = false, bool reboot = false, bool editPending = false, bool sameBootReceipt = false, bool create = false,
        bool interruptedPlan = false, bool admittedPlan = false, bool canvas = false, bool verifiedPlan = false,
        bool membership = false, string? late = null, bool drain = false, bool missingClaim = false, bool desktop = false,
        bool typedRead = false, bool pairedNativeBench = false, bool trustPairedIssuer = true)
    {
        var id = Guid.NewGuid().ToString("D");
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Twig.OwnerFixtures", id);
        var home = Path.Combine(root, "home");
        var work = Path.Combine(root, "work");
        var security = new DirectorySecurity();
        using var identity = WindowsIdentity.GetCurrent();
        security.SetOwner(identity.User!);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new(identity.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(root).Create(security);
        Process? owner = null;
        Task<string>? ownerErrors = null;
        Task<string>? ownerOutput = null;
        GitHubCoreSpineTests.Fixture? github = null;
        try
        {
            Directory.CreateDirectory(work);
            using var bindings = new ConnectionBindingService(home);
            var config = new TwigConfiguration { Provider = "twig", NativeDatabase = "qualification" };
            var factory = new CoreWorkspaceFactory(config, TwigPaths.BuildPaths(Path.Combine(work, ".twig"), config, work),
                bindings, Substitute.For<IAuthenticationProvider>());
            if (remote == "ado") await new NativePublicationConsumerTests().InitializeOwnerWorkspace(home, work);
            else if (remote == "github")
            {
                github = new GitHubCoreSpineTests.Fixture(home, root: work);
                await github.Initialize(explicitStore: false);
            }
            else
            {
                InitCommandTestFixture.InitTempWorktree(work).ShouldBeTrue();
                var setup = await new NativeConnectionSetup(home).InitializeFreshAsync(new(work, new NativeTwigSetupTarget("qualification")));
                setup.IsSuccess.ShouldBeTrue(setup.IsSuccess ? "" : setup.Error.Message);
                var inventory = (await NativeCoreExecution.InventoryAsync(bindings.RegistryPath)).Value;
                (await NativeCoreExecution.ActivateAsync(bindings.RegistryPath, inventory, inventory.Digest, true, true)).IsSuccess.ShouldBeTrue();
            }
            using var handle = remote is null ? (await factory.OpenAsync(default)).Value : null;
            for (int i = 0; remote is null && i < (concurrent ? 3 : 1); i++)
            {
                var seed = (await handle!.Workspace.StageSeedAsync(NativeProvider.ItemType, FieldValues.Empty
                    .Set(NativeProvider.Title, FieldValue.String("original")).Set(NativeProvider.StateField, FieldValue.String("Open")), default)).Value;
                var preview = (await handle.Workspace.PreviewDraftAsync(seed.Key, default)).Value;
                (await handle.Workspace.SaveDraftAsync(preview, default)).Value.EffectsVerified.ShouldBeTrue();
            }
            var packages = Environment.GetEnvironmentVariable("TWIG_TEST_PACKAGE_ROOT");
            var cli = packages is null ? Path.Combine(AppContext.BaseDirectory, "twig.exe")
                : Path.Combine(packages, "unpacked-cli", "twig.exe");
            var server = packages is null ? Path.Combine(AppContext.BaseDirectory, "Twig.Server.exe")
                : Path.Combine(packages, "unpacked-server", "server-win-x64", "Twig.Server.exe");
            var certificate = Environment.GetEnvironmentVariable("TWIG_TEST_OWNER_CERT")!;
            var desktopCanvas = desktop ? Environment.GetEnvironmentVariable("TWIG_TEST_DESKTOP_CANVAS_ROOT") : null;
            if (desktopCanvas is not null && (!Path.IsPathFullyQualified(desktopCanvas)
                || !File.Exists(Path.Combine(desktopCanvas, "current.json"))))
                throw new ArgumentException("Supply an absolute extracted candidate Canvas package for the desktop fixture.");
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port.ToString();
            socket.Stop();
            await File.WriteAllLinesAsync(Path.Combine(root, "owner.fixture"), desktop
                ? [port, certificate, server, OwnerFixtureSelection.DesktopMode] : [port, certificate, server]);
            await File.WriteAllTextAsync(Path.Combine(root, "current.json"),
                $$"""{"privateDataDir":{{JsonSerializer.Serialize(home)}}}""");
            await using var nativeIssuer = pairedNativeBench
                ? await PairedNativeIssuer.StartAsync(root, home, server, handle.ShouldNotBeNull().Source.Connection, trustPairedIssuer)
                : null;
            var review = Guid.NewGuid().ToString("D");
            if (verifiedPlan)
            {
                var ado = remote == "ado";
                Func<string>? exportGitHub = null;
                var makeHandler = ado ? NativePublicationConsumerTests.OwnerFakeHttp() : GitHubCoreSpineTests.OwnerFakeHttp(out exportGitHub);
                using var identityHttp = new HttpClient(makeHandler());
                using var remoteBindings = new ConnectionBindingService(home, patHttpClient: identityHttp);
                void Configure(IServiceCollection services)
                {
                    services.AddSingleton<IConnectionBindingService>(remoteBindings);
                    services.AddSingleton(new CoreTransportOverride(makeHandler));
                    services.AddSingleton<Twig.Infrastructure.GitHub.IGitHubTokenSource>(new StartupHook.FixtureToken());
                }
                var paths = TwigPaths.BuildPaths(Path.Combine(work, ".twig"), config, work);
                var services = new ServiceCollection();
                Configure(services);
                services.AddCoreWorkspaceServices(await TwigConfiguration.LoadSplitAsync(paths, default), paths);
                using var runtime = services.BuildServiceProvider();
                using var origin = (await runtime.GetRequiredService<CoreWorkspaceFactory>().OpenAsync(default)).Value;
                var user = UserBenchStore.ForRegistry(remoteBindings.RegistryPath);
                var bench = (await user.SaveAsync(new(Guid.NewGuid(), "Verified seed fixture", []), 0)).Value;
                var status = (await user.ReadPlanStatusAsync(bench.Id)).Value;
                (await user.ChangePlanModeAsync(status.UserInstance, bench.Id, status.BenchRevision, status.Revision, true)).IsSuccess.ShouldBeTrue();
                var sibling = ItemKey.Remote(origin.Source.Connection.Provider, origin.Source.Connection.ResourceScope, ado ? "43" : "I_43");
                var title = ado ? "System.Title" : Twig.Providers.GitHub.GitHubProvider.Title;
                using var editor = (await NativeItemEditor.OpenAsync(work, bench.Id, origin.Source, Configure, default)).Value;
                var existing = (await editor.SelectAsync(sibling)).Value;
                (await editor.StageAsync(existing.Ticket, FieldValues.Empty.Set(title, existing.Values[title]))).IsSuccess.ShouldBeTrue();
                var target = ado ? (await editor.CreateSeedAsync(existing.Type)).Value
                    : (await editor.SelectAsync(ItemKey.Remote(origin.Source.Connection.Provider, origin.Source.Connection.ResourceScope, "I_opaque"))).Value;
                var changes = FieldValues.Empty.Set(title, FieldValue.String("reviewed content"));
                if (ado) changes = changes.Set(existing.StateField, existing.Values[existing.StateField]);
                (await editor.StageAsync(target.Ticket, changes)).IsSuccess.ShouldBeTrue();
                var staged = (await user.ReadPlanStatusAsync(bench.Id)).Value;
                var plan = (await NativePlanReview.ReviewAsync(work, bench.Id, staged.Sources, Configure, default)).Value;
                var scope = plan.Document.Scopes.Single().Scope;
                using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    { DataSource = scope.DatabasePath, Pooling = false }.ToString());
                db.Open();
                using var cut = db.CreateCommand();
                cut.CommandText = """
                    CREATE TRIGGER fixture_cleanup BEFORE UPDATE OF document ON core_snapshots
                    WHEN json_array_length(NEW.document,'$.Drafts') < json_array_length(OLD.document,'$.Drafts')
                    BEGIN SELECT RAISE(ABORT,'stop before scope cleanup'); END;
                    """;
                cut.ExecuteNonQuery();
                var applied = (await plan.ApplyAsync()).Value;
                applied.Status.ShouldBe("VerifiedDeliveryPending", applied.Error?.Message);
                cut.CommandText = "DROP TRIGGER fixture_cleanup";
                cut.ExecuteNonQuery();
                var scopeStore = (await Twig.Store.Sqlite.SqliteStore.OpenAsync(scope.DatabasePath, default, scope.StoreInstance)).Value;
                var verified = (await scopeStore.ReadAsync(origin.Source.Connection, default)).Value;
                var receipt = verified.Journal.Single();
                receipt.Status.ShouldBe(OpStatus.Verified);
                var published = ado ? verified.VerifiedSeedTarget(origin.Source.Connection, target.Item).ShouldNotBeNull() : target.Item;
                if (exportGitHub is not null) await File.WriteAllTextAsync(Path.Combine(root, "fixture-github-item.json"), exportGitHub());
                await StartOwner();
                for (var i = 0; i < 2; i++)
                {
                    var reply = await Cli(null, "plan", "continue", plan.Digest, "--bench", bench.Id.ToString("D"), "-o", "json");
                    reply.Code.ShouldBe(0, reply.Error + reply.Output);
                    using var json = JsonDocument.Parse(reply.Output);
                    json.RootElement.GetProperty("status").GetString().ShouldBe("Complete", reply.Output);
                    json.RootElement.GetProperty("units").GetArrayLength().ShouldBe(2);
                    await Restart();
                }
                var result = (await scopeStore.ReadAsync(origin.Source.Connection, default)).Value;
                result.RetainedItems.ShouldBeEmpty();
                result.Journal.Single().Attempt.ShouldBe(receipt.Attempt);
                var pins = (await user.ReadAsync()).Value.Benches.Single().Selectors;
                if (ado) pins.Single().Item.ShouldBe(published);
                else pins.ShouldBeEmpty();
                (await user.ReadEditorCapturesAsync(default)).Value.ShouldAllBe(capture => capture.Settled);
                File.Exists(Path.Combine(root, "unexpected-plan-write")).ShouldBeFalse();
                return;
            }
            if (interruptedPlan)
            {
                var user = UserBenchStore.ForRegistry(bindings.RegistryPath);
                var item = (await handle!.Workspace.SnapshotAsync(default)).Value.Items.Single().Key;
                var bench = (await user.SaveAsync(new(Guid.NewGuid(), "Plan fixture",
                    admittedPlan ? [new(SelectorKind.Pin, item, connection: handle.Source.Connection)] : []), 0)).Value;
                var status = (await user.ReadPlanStatusAsync(bench.Id)).Value;
                (await user.ChangePlanModeAsync(status.UserInstance, bench.Id, status.BenchRevision, status.Revision, true)).IsSuccess.ShouldBeTrue();
                void Configure(IServiceCollection services) => services.AddSingleton<IConnectionBindingService>(bindings);
                using var editor = (await NativeItemEditor.OpenAsync(work, bench.Id, handle!.Source, Configure, default)).Value;
                var form = (await editor.SelectAsync(item)).Value;
                (await editor.StageAsync(form.Ticket, FieldValues.Empty.Set(NativeProvider.Title, admittedPlan
                    ? form.Values[NativeProvider.Title] : FieldValue.String("never published")))).IsSuccess.ShouldBeTrue();
                var staged = (await user.ReadPlanStatusAsync(bench.Id)).Value;
                var plan = (await NativePlanReview.ReviewAsync(work, bench.Id, staged.Sources, Configure, default)).Value;
                var retained = (await user.RetainPlanReviewAsync(plan.Document, default)).Value;
                if (admittedPlan)
                {
                    plan.Operations.ShouldBeEmpty();
                    (await user.AdvancePlanReviewAsync(retained, true, 0, 1, default)).IsSuccess.ShouldBeTrue();
                    (await user.AdmitPlanCaptureAsync(retained, 0, plan.Document.Scopes.Single().Captures.Single().Id, default)).IsSuccess.ShouldBeTrue();
                }
                var scope = plan.Document.Scopes.Single().Scope;
                var scopeStore = (await Twig.Store.Sqlite.SqliteStore.OpenAsync(scope.DatabasePath, default, scope.StoreInstance)).Value;
                long? settledVersion = null;
                await StartOwner();
                var commands = admittedPlan
                    ? new[] { ("observe", "Admitted"), ("continue", "Delivered"), ("continue", "Delivered"), ("observe", "Delivered") }
                    : [("observe", "Unadmitted"), ("continue", "Unadmitted"), ("abandon-unadmitted", "Abandoned"), ("observe", "Abandoned")];
                foreach (var (verb, state) in commands)
                {
                    var reply = await Cli(null, "plan", verb, plan.Digest, "--bench", bench.Id.ToString("D"), "-o", "json");
                    reply.Code.ShouldBe(0, reply.Error);
                    using var json = JsonDocument.Parse(reply.Output);
                    json.RootElement.GetProperty("units")[0].GetProperty("state").GetString().ShouldBe(state, reply.Output);
                    if (admittedPlan && verb == "continue")
                    {
                        var deliveredScope = (await scopeStore.ReadAsync(scope.Source.Connection, default)).Value;
                        deliveredScope.RetainedItems.ShouldBeEmpty();
                        deliveredScope.Journal.ShouldBeEmpty();
                        if (settledVersion is not null) deliveredScope.Version.ShouldBe(settledVersion.Value);
                        settledVersion = deliveredScope.Version;
                        await Restart();
                    }
                }
                (await user.ReadEditorCapturesAsync(default)).Value.Single().Settled.ShouldBe(admittedPlan);
                (await user.ReadAsync()).Value.Benches.Single().Selectors.ShouldBe(bench.Selectors);
                (await handle.Workspace.ObserveItemsAsync([form.Item], default)).Value.Items.Single().Fields[NativeProvider.Title].Text.ShouldBe("original");
                return;
            }
            var displayBench = Guid.NewGuid();
            CoreWorkspaceDocument? projection = null;
            if (remote == "ado" || canvas || desktop)
            {
                var marker = await File.ReadAllBytesAsync(Path.Combine(work, ".twig", CoreWorkspaceFactory.FileName));
                projection = JsonSerializer.Deserialize(marker, CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument)!;
                if (canvas && remote is not null)
                {
                    var defs = new UserBenchStore(Path.Combine(home, "benches.db"));
                    var c = projection.Connection;
                    ItemKey Key(string id) => ItemKey.Remote(c.Provider, c.ResourceScope, id);
                    var selection = remote == "ado"
                        ? new Selector(SelectorKind.Subtree, Key("42"), hierarchyRelation: "Native.ParentForward", connection: c)
                        : new Selector(SelectorKind.Query, query: new(QueryKind.All), connection: c);
                    var selectors = remote == "ado" ? new[] { selection, new(SelectorKind.Pin, Key("43"), connection: c) } : [selection];
                    (await defs.SaveAsync(new(Guid.NewGuid(), "Provider selection", selectors), 0)).IsSuccess.ShouldBeTrue();
                    if (remote == "ado")
                        (await defs.SaveViewRulesAsync(work, c, 0, [new(SelectorKind.Pin, Key("43"), connection: c)])).IsSuccess.ShouldBeTrue();
                }
                var pin = ItemKey.Remote(projection.Connection.Provider, projection.Connection.ResourceScope, canvas || desktop ? "1" : "44");
                var pinned = await new UserBenchStore(Path.Combine(home, "benches.db")).SaveAsync(new(displayBench, "Unrelated pin",
                    [new(SelectorKind.Pin, pin, connection: projection.Connection)]), 0);
                pinned.IsSuccess.ShouldBeTrue();
                if (membership)
                {
                    (await new UserBenchStore(Path.Combine(home, "benches.db")).SaveAsync(new(Guid.NewGuid(), "Work query",
                        [new(SelectorKind.Query, query: new(QueryKind.Equal, NativeProvider.Title, FieldValue.String("original")),
                            connection: projection.Connection)]), 0)).IsSuccess.ShouldBeTrue();
                    var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
                    InitCommandTestFixture.InitTempWorktree(other).ShouldBeTrue();
                    var second = await new NativeConnectionSetup(home).InitializeFreshAsync(new(other, new NativeTwigSetupTarget("qualification")));
                    second.IsSuccess.ShouldBeTrue(second.IsSuccess ? "" : second.Error.Message);
                    second.Value.Source.Connection.ShouldBe(projection.Connection);
                    second.Value.Source.StoreInstance.ShouldNotBe(projection.DatabaseInstance);
                    var defs = new UserBenchStore(Path.Combine(home, "benches.db"));
                    var today = DateTimeOffset.UtcNow.UtcDateTime.Date;
                    foreach (var defect in new[] { "current", "wrong team", "gap", "overlap", "undated", "offset", "stale" })
                    {
                        var team = Guid.NewGuid().ToString("D");
                        var calendarTeam = defect == "wrong team" ? Guid.NewGuid().ToString("D") : team;
                        var iterations = new List<PlanningIteration> { new("original", today.AddDays(-1), today) };
                        if (defect == "gap") iterations.Add(new("later", today.AddDays(2), today.AddDays(3)));
                        if (defect == "overlap") iterations.Add(new("another", today, today.AddDays(2)));
                        if (defect == "undated") iterations.Add(new("unknown", null, null));
                        (await defs.SavePlanningAsync(projection.Connection, calendarTeam, new(
                            DateTimeOffset.UtcNow.AddHours(defect == "stale" ? -25 : 0), [], [.. iterations], [], calendarTeam))).IsSuccess.ShouldBeTrue();
                        var query = new Query(QueryKind.Iteration, NativeProvider.Title,
                            FieldValue.Strings([defect is "offset" or "gap" ? "@Current+1" : "@Current"]), planningTeam: team);
                        (await defs.SaveAsync(new(Guid.NewGuid(), "Calendar " + defect,
                            [new(SelectorKind.Query, query: query, connection: projection.Connection)]), 0)).IsSuccess.ShouldBeTrue();
                    }
                    (await defs.SaveAsync(new(Guid.NewGuid(), "Incomplete pins", [
                        new(SelectorKind.Pin, pin, connection: projection.Connection),
                        new(SelectorKind.Pin, ItemKey.Remote(projection.Connection.Provider, projection.Connection.ResourceScope, "99"),
                            connection: projection.Connection)]), 0)).IsSuccess.ShouldBeTrue();
                    (await defs.SaveAsync(new(Guid.NewGuid(), "Empty query", [new(SelectorKind.Query,
                        query: new(QueryKind.Equal, NativeProvider.Title, FieldValue.String("no matching title")),
                        connection: projection.Connection)]), 0)).IsSuccess.ShouldBeTrue();
                }
            }
            await StartOwner();
            if (nativeIssuer is not null)
            {
                await nativeIssuer.CheckConsumerAsync(id, root, home);
                (await Cli(null, "server", "stop", "-o", "json")).Code.ShouldBe(0);
                await owner.ShouldNotBeNull().WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await nativeIssuer.CheckStoppedAsync(id, root, home, await ownerOutput.ShouldNotBeNull(), await ownerErrors.ShouldNotBeNull());
                return;
            }
            if (typedRead)
            {
                var store = handle.ShouldNotBeNull().Source.StoreInstance.ToString("D");
                var empty = await Cli(null, "bench", "list", "-o", "ids");
                empty.Code.ShouldBe(0, empty.Error);
                empty.Output.ShouldBeEmpty();
                var item = await Cli(null, "show", "1", "--connection", store, "-o", "json");
                item.Code.ShouldBe(0, item.Error);
                using var json = JsonDocument.Parse(item.Output);
                json.RootElement.GetProperty("connection").GetString().ShouldBe(store);
                json.RootElement.GetProperty("id").GetString().ShouldBe("1");
                json.RootElement.GetProperty("fields").GetProperty(NativeProvider.Title).GetProperty("value")
                    .GetString().ShouldBe("original");
                var minimal = await Cli(null, "show", "--id", "1", "--connection", store, "-o", "ids");
                minimal.Code.ShouldBe(0, minimal.Error);
                minimal.Output.TrimEnd().ShouldBe("1");
                var denied = await Cli(null, "show", "1", "--connection", Guid.NewGuid().ToString("D"), "-o", "json");
                denied.Code.ShouldBe(1);
                denied.Output.ShouldBeEmpty();
                denied.Error.ShouldContain("not authorized");
                var conflict = await Cli(null, "show", "1", "--id", "2", "--connection", store, "-o", "json");
                conflict.Code.ShouldBe(2);
                conflict.Output.ShouldBeEmpty();
                (await Cli(null, "server", "stop", "-o", "json")).Code.ShouldBe(0);
                await owner!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                return;
            }
            if (desktop)
            {
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
                using var status = JsonDocument.Parse(await http.GetStringAsync($"https://localhost:{port}/api/v1/status"));
                status.RootElement.GetProperty("desktopDeveloperMode").GetString().ShouldBe("native-only-v1");
                var desktopRun = await File.ReadAllLinesAsync(Path.Combine(home, "owner.run"));
                status.RootElement.GetProperty("executionSession").GetString().ShouldBe($"local-execution-v2/{desktopRun[0]}");
                var discovery = await Cli(null, "server", "endpoint", "-o", "json");
                discovery.Code.ShouldBe(0, discovery.Error);
                using var discovered = JsonDocument.Parse(discovery.Output);
                var selection = discovered.RootElement.GetProperty("selectionId").GetString()!;
                Task<(int Code, string Output, string Error)> Selected(string selector) =>
                    Cli(null, "server", "endpoint", "--selection", selector, "-o", "json");
                await RefusesSelection("https://localhost:9999");
                await RefusesSelection(new string('0', 64));
                string? publishedRegistration = null;
                if (desktopCanvas is null) await RefusesSelection(selection);
                if (desktopCanvas is not null)
                {
                    var exact = await Selected(selection);
                    exact.Code.ShouldBe(0, exact.Error);
                    using var matched = JsonDocument.Parse(exact.Output);
                    matched.RootElement.GetProperty("origin").GetString().ShouldBe($"https://localhost:{port}");
                    matched.RootElement.GetProperty("certificateThumbprint").GetString().ShouldBe(certificate);
                    matched.RootElement.GetProperty("selectionId").GetString().ShouldBe(selection);
                    matched.RootElement.GetProperty("serverId").GetString().ShouldBe(id);
                    matched.RootElement.GetProperty("executionSession").GetString().ShouldBe($"local-execution-v2/{desktopRun[0]}");
                    var clean = await CliCore(null, ["server", "endpoint", "--selection", selection, "-o", "json"], isolatedDiscovery: true);
                    clean.Code.ShouldBe(0, clean.Error);
                    clean.Output.ShouldBe(exact.Output);
                    var stale = await CliCore(null, ["server", "endpoint", "--selection", selection, "-o", "json"],
                        isolatedDiscovery: false, staleFixture: true);
                    stale.Code.ShouldBe(0, stale.Error);
                    stale.Output.ShouldBe(exact.Output);
                    using (var file = new FileStream(DesktopDiscovery.RecordPath(selection), FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(file))
                        publishedRegistration = await reader.ReadToEndAsync();
                    var alternate = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                    await RefusesUnadmitted(alternate, "No registration");
                    var expired = publishedRegistration.Split('\n');
                    expired[4] = "1";
                    await RefusesRecord(alternate, string.Join('\n', expired), "expired");
                    await RefusesRecord(alternate, "not a registration", "Invalid");
                    await RefusesRecord(alternate, publishedRegistration, "did not confirm");
                    var origin = new Uri($"https://localhost:{port}");
                    using var ownerHttp = new HttpClient(new HttpClientHandler
                    {
                        UseDefaultCredentials = true,
                        UseProxy = false,
                        AllowAutoRedirect = false
                    }) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(15) };
                    const string pagePath = "/canvas?hosting=twig";
                    using var anonymousPage = await http.GetAsync(new Uri(origin, pagePath));
                    anonymousPage.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
                    anonymousPage.Headers.WwwAuthenticate.Select(value => value.Scheme).ShouldContain("Negotiate");
                    using var page = await ownerHttp.GetAsync(pagePath);
                    page.StatusCode.ShouldBe(HttpStatusCode.OK);
                    page.Content.Headers.ContentType?.MediaType.ShouldBe("text/html");
                    page.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("connect-src 'self'");
                    using var entry = await ownerHttp.GetAsync("/canvas-entry.js");
                    entry.StatusCode.ShouldBe(HttpStatusCode.OK);
                    entry.Content.Headers.ContentType?.MediaType.ShouldBe("text/javascript");
                    entry.Headers.GetValues("X-Twig-Canvas-Version").Single()
                        .ShouldBe(page.Headers.GetValues("X-Twig-Canvas-Version").Single());
                }
                (await Cli(null, "plan", "continue", "foreign", "--bench", displayBench.ToString("D"), "-o", "json")).Code.ShouldBe(2);
                var refresh = await Cli(null, "workspace", "--bench", "Unrelated pin", "--refresh", "-o", "json");
                refresh.Code.ShouldBe(0, refresh.Error);
                var marker = Path.Combine(work, ".twig", CoreWorkspaceFactory.FileName);
                Should.Throw<IOException>(() => { using var rewrite = File.OpenWrite(marker); });
                if (Environment.GetEnvironmentVariable("TWIG_DESKTOP_HANDOFF") is { } handoff)
                {
                    if (!Path.IsPathFullyQualified(handoff)) throw new ArgumentException("Supply an absolute path to a new handoff file.");
                    await using (var ready = new FileStream(handoff, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await using (var writer = new StreamWriter(ready)) await writer.WriteLineAsync(root);
                    var clock = Stopwatch.StartNew();
                    while (!File.Exists(Path.Combine(root, "desktop.finished")) && clock.Elapsed < TimeSpan.FromMinutes(20))
                    {
                        if (owner!.HasExited) throw new InvalidOperationException("The selected desktop owner exited.");
                        await Task.Delay(500);
                    }
                    if (!File.Exists(Path.Combine(root, "desktop.finished"))) throw new TimeoutException("Desktop handoff expired.");
                }
                (await Cli(null, "server", "stop", "-o", "json")).Code.ShouldBe(0);
                await owner!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await RefusesSelection(selection);
                if (publishedRegistration is not null)
                {
                    File.Exists(DesktopDiscovery.RecordPath(selection)).ShouldBeFalse();
                    await RefusesUnadmitted(selection, "No registration");
                    await RefusesRecord(selection, publishedRegistration, "refused");
                }
                owner.HasExited.ShouldBeTrue();
                return;

                async Task RefusesSelection(string selector)
                {
                    var refusal = await Selected(selector);
                    refusal.Code.ShouldNotBe(0);
                    refusal.Output.ShouldBeEmpty();
                    refusal.Error.ShouldNotBeNullOrWhiteSpace();
                }

                async Task RefusesUnadmitted(string selector, string reason)
                {
                    var refusal = await CliCore(null, ["server", "endpoint", "--selection", selector, "-o", "json"], isolatedDiscovery: true);
                    refusal.Code.ShouldBe(1);
                    refusal.Output.ShouldBeEmpty();
                    refusal.Error.ShouldContain(reason, Case.Insensitive);
                }

                async Task RefusesRecord(string selector, string contents, string reason)
                {
                    var path = DesktopDiscovery.RecordPath(selector);
                    await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await using (var writer = new StreamWriter(stream))
                        await writer.WriteAsync(contents);
                    try { await RefusesUnadmitted(selector, reason); }
                    finally { File.Delete(path); }
                }
            }
            if (late is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(root, "park-read"), "");
                var old = Cli(null, "workspace", "--bench", "Unrelated pin", "--refresh", "-o", "json");
                try
                {
                    var wait = Stopwatch.StartNew();
                    while (!File.Exists(Path.Combine(root, "observed-before-change")))
                    {
                        if (old.IsCompleted) throw new InvalidOperationException((await old).Error);
                        wait.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
                        await Task.Delay(25);
                    }
                    if (late == "deny") await File.WriteAllTextAsync(Path.Combine(root, "deny-read"), "");
                    var newer = late == "save"
                        ? await Cli(null, "update", "System.Title", "later saved title", "--id", "44", "--review", Guid.NewGuid().ToString())
                        : await Cli(null, "workspace", "--bench", "Unrelated pin", "--refresh", "-o", "json");
                    newer.Code.ShouldBe(late == "deny" ? 1 : 0, newer.Error + newer.Output);
                }
                finally { await File.WriteAllTextAsync(Path.Combine(root, "release-read"), ""); }
                var superseded = await old;
                superseded.Code.ShouldNotBe(0); superseded.Error.ShouldContain("superseded");
                var read = await Cli(null, "workspace", "--bench", "Unrelated pin", "-o", "json");
                using var doc = JsonDocument.Parse(read.Output);
                doc.RootElement.GetProperty("membership").GetProperty("state").GetString()
                    .ShouldBe(late == "save" ? "Unknown" : late == "deny" ? "Denied" : "Known");
                return;
            }
            if (canvas)
            {
                var mirror = remote is null ? null : (await Twig.Store.Sqlite.SqliteStore.OpenAsync(
                    projection!.DatabasePath, default, projection.DatabaseInstance)).Value;
                var initialMirror = mirror is null ? null : (await mirror.ReadAsync(projection!.Connection, default)).Value;
                var test = Path.Combine(Environment.GetEnvironmentVariable("TWIG_TEST_CANVAS_CHECKOUT")!, "tests", "released-owner-browser.mjs");
                using var browser = Run("node", false, remote is not null ? [test, cli, remote] : membership ? [test, cli, "membership"] : [test, cli]);
                var errors = browser.StandardError.ReadToEndAsync();
                var output = browser.StandardOutput.ReadToEndAsync();
                try { await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90)); }
                finally { if (!browser.HasExited) browser.Kill(true); }
                browser.ExitCode.ShouldBe(0, await errors + await output);
                if (remote == "ado")
                {
                    var defs = new UserBenchStore(Path.Combine(home, "benches.db"));
                    var c = projection!.Connection;
                    await File.WriteAllTextAsync(Path.Combine(root, "park-read"), "");
                    var previous = Cli(null, "workspace", "--bench", "Provider selection", "--refresh", "-o", "json");
                    try
                    {
                        var wait = Stopwatch.StartNew();
                        while (!File.Exists(Path.Combine(root, "observed-before-change")))
                        {
                            if (previous.IsCompleted) throw new InvalidOperationException((await previous).Error);
                            wait.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
                            await Task.Delay(25);
                        }
                        (await defs.SaveViewRulesAsync(work, c, 1, [new(SelectorKind.Subtree,
                            ItemKey.Remote(c.Provider, c.ResourceScope, "43"), hierarchyRelation: "Native.ParentForward", connection: c)])).IsSuccess.ShouldBeTrue();
                    }
                    finally { await File.WriteAllTextAsync(Path.Combine(root, "release-read"), ""); }
                    var superseded = await previous;
                    superseded.Code.ShouldNotBe(0);
                    superseded.Error.ShouldContain("superseded");
                    var stale = await Cli(null, "workspace", "--bench", "Provider selection", "-o", "json");
                    using var before = JsonDocument.Parse(stale.Output);
                    before.RootElement.GetProperty("membership").GetProperty("exactTotal").ValueKind.ShouldBe(JsonValueKind.Null);
                    var after = await Cli(null, "workspace", "--bench", "Provider selection", "--refresh", "-o", "json");
                    after.Code.ShouldBe(0, after.Error + after.Output);
                    using var refreshed = JsonDocument.Parse(after.Output);
                    refreshed.RootElement.GetProperty("membership").GetProperty("items").EnumerateArray().Single()
                        .GetProperty("item").GetString().ShouldBe("42");
                }
                if (mirror is not null)
                    (await mirror.ReadAsync(projection!.Connection, default)).Value.Version.ShouldBe(initialMirror!.Version,
                        "Inspecting or acquiring provider membership must not update the workspace mirror.");
                if (membership || remote is not null) return;
                var state = (await handle!.Workspace.SnapshotAsync(default)).Value;
                var item = (await handle.Workspace.ObserveItemsAsync([state.Items.Single().Key], default)).Value.Items.Single();
                item.Fields[NativeProvider.Title].Text.ShouldBe("private qualification words");
                state.Journal.Count(entry => entry.Status == OpStatus.Verified).ShouldBe(2); // Seed and one publication.
                return;
            }
            if (create && remote is not null)
            {
                var document = JsonSerializer.Deserialize(await File.ReadAllTextAsync(Path.Combine(work, ".twig", CoreWorkspaceFactory.FileName)),
                    CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument)!;
                var store = (await Twig.Store.Sqlite.SqliteStore.OpenAsync(document.DatabasePath)).Value;
                var current = (await store.ReadAsync(document.Connection, default)).Value;
                var ado = remote == "ado";
                var title = ado ? "System.Title" : Twig.Providers.GitHub.GitHubProvider.Title;
                var fields = FieldValues.Empty.Set(title, FieldValue.String("reviewed seed")).Set(
                    ado ? "System.State" : Twig.Providers.GitHub.GitHubProvider.StateField, FieldValue.String(ado ? "To Do" : "OPEN"));
                var seed = new Seed(ItemKey.Local(Guid.NewGuid()), ado ? "Fixture.Task" : Twig.Providers.GitHub.GitHubProvider.Untyped, fields,
                    parent: ado ? ItemKey.Remote(document.Connection.Provider, document.Connection.ResourceScope, "42") : null,
                    parentRelation: ado ? "Native.ParentForward" : null);
                (await store.CommitAsync(document.Connection, current.Version, new(current.Version + 1, current.Items, current.Relationships,
                    current.RetainedItems.Add(seed), current.Plans, current.Journal, current.Mappings, current.Benches), default)).Value.ShouldBe(current.Version + 1);
                var seedId = seed.Key.LocalId.ToString("D");
                var submit = Cli(null, "seed", "publish", "--local-id", seedId, "--review", review);
                if (ado)
                {
                    var timer = Stopwatch.StartNew();
                    while (!File.Exists(Path.Combine(root, "parked-remote-readback")))
                    {
                        if (submit.IsCompleted) throw new InvalidOperationException("ADO did not reach readback: " + await submit);
                        timer.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
                        await Task.Delay(50);
                    }
                    var parent = await Cli(null, "update", title, "parent", "--id", "42", "--review", Guid.NewGuid().ToString());
                    Match(parent.Output).GetProperty("state").GetString().ShouldBe("Queued");
                    var unrelated = await Cli(null, "update", title, "disjoint", "--id", "43", "--review", Guid.NewGuid().ToString());
                    unrelated.Code.ShouldBe(0, unrelated.Error + unrelated.Output);
                    await File.WriteAllTextAsync(Path.Combine(root, "release-remote-readback"), "");
                }
                var published = await submit;
                published.Code.ShouldBe(0, published.Output + published.Error);
                var final = (await store.ReadAsync(document.Connection, default)).Value;
                final.VerifiedSeedTarget(document.Connection, seed.Key)!.NativeId.ShouldBe(ado ? "45" : "I_opaque");
                await Restart();
                var duplicate = await Cli(null, "seed", "publish", "--local-id", seedId, "--review", review);
                Match(duplicate.Output).GetProperty("submission").GetGuid().ShouldBe(Match(published.Output).GetProperty("submission").GetGuid());
                File.ReadAllLines(Path.Combine(root, "remote-creates")).Length.ShouldBe(1);
                return;
            }
            if (create)
            {
                var seed = (await handle!.Workspace.StageSeedAsync(NativeProvider.ItemType, FieldValues.Empty
                    .Set(NativeProvider.Title, FieldValue.String("reviewed seed")).Set(NativeProvider.StateField, FieldValue.String("Open")), default)).Value;
                var seedId = seed.Key.LocalId.ToString("D");
                var publication = Cli(null, "seed", "publish", "--local-id", seedId, "--review", review);
                var timer = Stopwatch.StartNew();
                async Task Parked(string phase)
                {
                    while (!File.Exists(Path.Combine(root, "parked-" + phase)))
                    {
                        if (publication.IsCompleted) throw new InvalidOperationException("Create did not park: " + await publication);
                        timer.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(25));
                        await Task.Delay(50);
                    }
                }
                await Parked("receipt");
                if (reboot)
                {
                    var first = Match((await Cli(null, "seed", "--find", "--local-id", seedId)).Output);
                    if (drain)
                    {
                        var stop = Cli(null, "server", "stop", "-o", "json");
                        await Task.Delay(1000);
                        owner!.HasExited.ShouldBeFalse();
                        Should.Throw<IOException>(() => File.Open(Path.Combine(home, "server.lock"),
                            FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
                        await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                        (await stop).Code.ShouldBe(0);
                    }
                    else owner!.Kill(true);
                    await owner.WaitForExitAsync();
                    owner.Dispose();
                    owner = null;
                    (await publication).Code.ShouldNotBe(0);
                    if (missingClaim)
                    {
                        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(home, "benches.db")};Pooling=False");
                        await db.OpenAsync();
                        using var damage = db.CreateCommand();
                        damage.CommandText = "DELETE FROM update_claims WHERE resource=$destination;";
                        damage.Parameters.AddWithValue("$destination", NativeCoreExecution.Destination(handle.Workspace.Connection));
                        (await damage.ExecuteNonQueryAsync()).ShouldBe(1);
                        owner = Run(server, false, ["--data-dir", home, "--port", port, "--https-certificate", certificate]);
                        await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        owner.ExitCode.ShouldNotBe(0);
                        (await owner.StandardError.ReadToEndAsync()).ShouldContain("claim inventory");
                        return;
                    }
                    await File.WriteAllTextAsync(Path.Combine(root, "release-receipt"), "");
                    await File.WriteAllTextAsync(Path.Combine(root, "release-readback"), "");
                    await StartOwner();
                    var waitingForProof = await Cli(null, "update", NativeProvider.Title, "blocked after restart", "--id", "1", "--review", Guid.NewGuid().ToString());
                    Match(waitingForProof.Output).GetProperty("state").GetString().ShouldBe("Queued");
                    var observedCreate = await Cli(null, "seed", "--observe", review, "--local-id", seedId);
                    observedCreate.Code.ShouldBe(0, observedCreate.Output + observedCreate.Error);
                    Match(observedCreate.Output).GetProperty("submission").GetGuid().ShouldBe(first.GetProperty("submission").GetGuid());
                    var originalCreate = (await handle.Workspace.SnapshotAsync(default)).Value;
                    originalCreate.VerifiedSeedTarget(handle.Workspace.Connection, seed.Key)!.NativeId.ShouldBe("2");
                    originalCreate.Plans.SelectMany(p => p.Operations).Count(op => op.Item == seed.Key).ShouldBe(1);
                    return;
                }
                var waiting = await Cli(null, "update", NativeProvider.Title, "disjoint", "--id", "1", "--review", Guid.NewGuid().ToString());
                Match(waiting.Output).GetProperty("state").GetString().ShouldBe("Queued");
                await File.WriteAllTextAsync(Path.Combine(root, "release-receipt"), "");
                await Parked("readback");
                var before = (await handle.Workspace.SnapshotAsync(default)).Value;
                before.Mappings.Single(m => m.Local == seed.Key).Remote.NativeId.ShouldBe("2");
                before.VerifiedSeedTarget(handle.Workspace.Connection, seed.Key).ShouldBeNull();
                (await handle.Workspace.ResolveTargetAsync(CoreHostContext.LocalAlias(seed.Key), false, default)).Value.ShouldBe(seed.Key);
                while (!(await Cli(null, "update", "--find", "--id", "1")).Output.Contains("\"Complete\"", StringComparison.Ordinal))
                    timer.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(25));
                var blocked = await Cli(null, "update", NativeProvider.Title, "same item", "--id", "2", "--review", Guid.NewGuid().ToString());
                Match(blocked.Output).GetProperty("state").GetString().ShouldBe("Queued");
                publication.IsCompleted.ShouldBeFalse();
                await File.WriteAllTextAsync(Path.Combine(root, "release-readback"), "");
                var published = await publication;
                published.Code.ShouldBe(0, published.Error + published.Output);
                await Restart();
                var recovered = await Cli(null, "seed", "--observe", review, "--local-id", seedId);
                Match(recovered.Output).GetProperty("submission").GetGuid().ShouldBe(Match(published.Output).GetProperty("submission").GetGuid());
                var final = (await handle.Workspace.SnapshotAsync(default)).Value;
                final.VerifiedSeedTarget(handle.Workspace.Connection, seed.Key)!.NativeId.ShouldBe("2");
                return;
            }
            if (concurrent)
            {
                var (aId, bId, cId) = remote is null ? ("1", "2", "3") : ("42", "43", "44");
                var title = remote switch { "ado" => "System.Title", "github" => Twig.Providers.GitHub.GitHubProvider.Title, _ => NativeProvider.Title };
                using var http = new HttpClient(new HttpClientHandler { UseDefaultCredentials = true, UseProxy = false })
                    { BaseAddress = new($"https://localhost:{port}") };
                string? displayPath = null;
                if (projection is not null)
                {
                    using var status = JsonDocument.Parse(await http.GetStringAsync("/api/v1/status"));
                    http.DefaultRequestHeaders.Add("X-Twig-Execution", status.RootElement.GetProperty("executionSession").GetString());
                    http.DefaultRequestHeaders.Add("X-Twig-Bench", "1");
                    using var enrolled = await http.PostAsync("/api/v1/windows-enroll", new StringContent(
                        $$"""{"viewId":null,"profileId":"{{Guid.NewGuid():D}}"}""", System.Text.Encoding.UTF8, "application/json"));
                    var enrollment = await enrolled.Content.ReadAsStringAsync();
                    enrolled.IsSuccessStatusCode.ShouldBeTrue(enrollment);
                    using var pair = JsonDocument.Parse(enrollment);
                    http.DefaultRequestHeaders.Authorization = new("Bearer", pair.RootElement.GetProperty("contentCapability").GetString());
                    var view = pair.RootElement.GetProperty("viewId").GetGuid();
                    displayPath = $"/api/v2/views/{view:D}/benches/{displayBench:D}/partitions/{projection.DatabaseInstance:D}/page";
                    async Task Membership(string expected, int? total)
                    {
                        var cliRead = await Cli(null, "workspace", "--bench", displayBench.ToString("D"), "-o", "json");
                        cliRead.Code.ShouldBe(expected == "Known" ? 0 : 1, cliRead.Error);
                        using var cliResult = JsonDocument.Parse(cliRead.Output);
                        using var canvasResult = JsonDocument.Parse(await http.GetStringAsync(
                            $"/api/v2/views/{view:D}/benches/{displayBench:D}/partitions"));
                        var a = cliResult.RootElement.GetProperty("membership");
                        var b = canvasResult.RootElement.GetProperty("membership");
                        a.GetRawText().ShouldBe(b.GetRawText());
                        a.GetProperty("state").GetString().ShouldBe(expected);
                        if (total is { } n) a.GetProperty("exactTotal").GetInt32().ShouldBe(n);
                        else a.GetProperty("exactTotal").ValueKind.ShouldBe(JsonValueKind.Null);
                    }
                    await Membership("Unknown", null);
                    var staged = await Cli(null, "update", title, "parked-read-witness", "--id", cId, "--local");
                    staged.Code.ShouldBe(0, staged.Error + staged.Output);
                    // Grants come from an exact provider read, never from that local edit.
                    var authorized = await Cli(null, "update", "--find", "--id", cId);
                    authorized.Output.ShouldContain("NotFound");
                    await Membership("Known", 1);
                    var directory = displayPath[..displayPath.LastIndexOf("/partitions/", StringComparison.Ordinal)] + "/partitions";
                    using var inventory = JsonDocument.Parse(await http.GetStringAsync(directory));
                    var provider = inventory.RootElement.GetProperty("partitions").EnumerateArray()
                        .Select(x => x.GetGuid()).Single(id => id != projection.DatabaseInstance);
                    var fresh = await http.GetStringAsync($"{directory}/{provider:D}/page");
                    fresh.ShouldContain("\"kind\":\"provider\"");
                    fresh.ShouldNotContain("parked-read-witness");
                }
                var a = Cli(null, "update", title, "A", "--id", aId, "--review", review);
                var waiting = Stopwatch.StartNew();
                while (true)
                {
                    if (remote is null ? (await Cli(null, "update", "--find", "--id", aId)).Output.Contains("\"Running\"", StringComparison.Ordinal)
                        : File.Exists(Path.Combine(root, "provider-a"))) break;
                    if (a.IsCompleted) throw new InvalidOperationException("Original never parked: " + (await a));
                    if (waiting.Elapsed > TimeSpan.FromSeconds(12)) throw new TimeoutException("Original never entered dispatch.");
                    await Task.Delay(50);
                }
                if (displayPath is not null)
                {
                    var successes = 0;
                    var timer = Stopwatch.StartNew();
                    for (var i = 0; i < 100; i++)
                    {
                        using var page = await http.GetAsync(displayPath);
                        var content = await page.Content.ReadAsStringAsync();
                        if (page.IsSuccessStatusCode)
                        {
                            content.ShouldContain("parked-read-witness");
                            successes++;
                        }
                        else
                        {
                            using var refused = JsonDocument.Parse(content);
                            refused.RootElement.GetProperty("code").GetString().ShouldBeOneOf("RefreshRequired", "Busy", "ViewChanged");
                        }
                    }
                    timer.Stop();
                    log.WriteLine($"100 daemon page reads while ADO response was parked: {successes} content, {100-successes} typed refusals, {timer.ElapsedMilliseconds} ms.");
                    timer.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
                    successes.ShouldBeGreaterThan(0);
                    a.IsCompleted.ShouldBeFalse();
                }
                log.WriteLine($"Parked {remote ?? "Twig"} provider after {waiting.ElapsedMilliseconds} ms.");
                var parked = Stopwatch.StartNew();
                var b = await Cli(null, "update", title, "B", "--id", bId, "--review", Guid.NewGuid().ToString());
                b.Code.ShouldBe(0, b.Error + b.Output);
                log.WriteLine($"Disjoint update settled at {parked.ElapsedMilliseconds} ms.");
                if (remote is not null) File.Exists(Path.Combine(root, "provider-b")).ShouldBeTrue();
                var c = await Cli(null, "update", title, "C", "--id", cId, "--local");
                c.Code.ShouldBe(0, c.Error + c.Output);
                log.WriteLine($"Local edit settled at {parked.ElapsedMilliseconds} ms.");
                if (remote is not null)
                {
                    var note = await Cli(null, "note", "--id", bId, "--text", "disjoint note", "--review", Guid.NewGuid().ToString());
                    note.Code.ShouldBe(0, note.Output + note.Error);
                    Match(note.Output).GetProperty("state").GetString().ShouldBe("Complete");
                    log.WriteLine($"Disjoint note settled at {parked.ElapsedMilliseconds} ms.");
                }
                a.IsCompleted.ShouldBeFalse();
                var queuedReview = Guid.NewGuid().ToString("D");
                if (remote is null)
                {
                    var queued = await Cli(null, "update", title, "stale", "--id", aId, "--review", queuedReview);
                    Match(queued.Output).GetProperty("state").GetString().ShouldBe("Queued");
                }
                var aResult = await a;
                aResult.Code.ShouldBe(0, aResult.Error + aResult.Output);
                waiting.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(30));
                if (remote is null)
                {
                    var deadline = Stopwatch.StartNew();
                    while (!(await Cli(null, "update", "--find", "--id", aId)).Output.Contains("\"ReviewRequired\"", StringComparison.Ordinal))
                    {
                        deadline.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "the earlier submission must advance without another submit");
                        await Task.Delay(50);
                    }
                }
                await Restart();
                var document = JsonSerializer.Deserialize(await File.ReadAllTextAsync(Path.Combine(work, ".twig", CoreWorkspaceFactory.FileName)),
                    CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument)!;
                var store = (await Twig.Store.Sqlite.SqliteStore.OpenAsync(document.DatabasePath)).Value;
                var stored = (await store.ReadAsync(document.Connection, default)).Value;
                stored.Items.Single(item => item.Key.NativeId == (remote == "github" ? "I_opaque" : aId)).Fields[title].Text.ShouldBe("A");
                stored.Items.Single(item => item.Key.NativeId == (remote == "github" ? "I_43" : bId)).Fields[title].Text.ShouldBe("B");
                stored.RetainedItems.Single(item => item.Key.NativeId == (remote == "github" ? "I_44" : cId)).Fields[title].Text.ShouldBe("C");
                return;
            }
            if (deliveryConflict)
                (await Cli(null, "update", NativeProvider.Title, "later intent", "--id", "1", "--local")).Code.ShouldBe(0);
            var prepared = await Cli("frozen from stdin", "update", NativeProvider.Title, "--stdin", "--id", "1", "--review", review, "--prepare");
            prepared.Code.ShouldBe(1, prepared.Error);
            var saved = Match(prepared.Output);
            saved.GetProperty("state").GetString().ShouldBe("Queued");
            if (casLosses)
            {
                var pending = await Cli(null, "update", "--submit", review, "--id", "1");
                pending.Code.ShouldBe(1, pending.Output + pending.Error);
                var row = Match(pending.Output);
                row.GetProperty("state").GetString().ShouldBe("Pending");
                row.GetProperty("submission").GetGuid().ShouldBe(saved.GetProperty("submission").GetGuid());
                var before = (await handle!.Workspace.SnapshotAsync(default)).Value;
                before.RetainedItems.Length.ShouldBe(3);
                if (begin)
                {
                    if (reboot)
                    {
                        casLosses = false;
                        await Restart();
                        var stopped = await Cli(null, "update", "--submit", review, "--id", "1");
                        Match(stopped.Output).GetProperty("state").GetString().ShouldBe("NotStarted", stopped.Output + stopped.Error);
                        Match(stopped.Output).GetProperty("submission").GetGuid().ShouldBe(saved.GetProperty("submission").GetGuid());
                    }
                    if (editPending)
                        (await Cli(null, "update", NativeProvider.Title, "later edit", "--id", "1", "--local")).Code.ShouldBe(0);
                    await File.WriteAllTextAsync(Path.Combine(root, "continue-local"), "");
                    var expected = reboot ? "NotStarted" : editPending ? "ReviewRequired" : "Complete";
                    var watch = Stopwatch.StartNew();
                    while (!(await Cli(null, "update", "--find", "--id", "1")).Output.Contains($"\"{expected}\"", StringComparison.Ordinal))
                    {
                        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(6), "the owner must resume the admitted reducer");
                        await Task.Delay(50);
                    }
                    var completed = (await handle.Workspace.SnapshotAsync(default)).Value;
                    if (reboot || editPending)
                    {
                        var authority = (await handle.Workspace.ObserveItemsAsync([completed.Items.Single().Key], default)).Value.Items.Single();
                        authority.Fields[NativeProvider.Title].Text.ShouldBe("original");
                        completed.Journal.Count(j => j.Status == OpStatus.Verified).ShouldBe(1);
                        if (editPending) completed.RetainedItems.OfType<LocalEdits>().Single().Changes[NativeProvider.Title].Text.ShouldBe("later edit");
                        if (editPending)
                        {
                            var replacement = Guid.NewGuid().ToString("D");
                            var refreshed = await Cli(null, "update", "--re-review", review, "--review", replacement, "--id", "1");
                            refreshed.Code.ShouldBe(1, refreshed.Output + refreshed.Error);
                            Match(refreshed.Output).GetProperty("state").GetString().ShouldBe("Queued", refreshed.Error);
                            using var details = JsonDocument.Parse(refreshed.Output);
                            var comparison = details.RootElement.GetProperty("replacement");
                            comparison.GetProperty("previousDigest").GetString().ShouldNotBe(comparison.GetProperty("digest").GetString());
                            comparison.GetProperty("previousCapture").GetString().ShouldNotBe(comparison.GetProperty("capture").GetString());
                            comparison.GetProperty("previousReview").GetGuid().ShouldBe(Guid.Parse(review));
                            var published = await Cli(null, "update", "--submit", replacement, "--id", "1");
                            var deadline = Stopwatch.StartNew();
                            while (Match(published.Output).GetProperty("state").GetString() is "Pending" or "Claimed" or "Running" or "Settling")
                            {
                                deadline.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(8));
                                await Task.Delay(50);
                                published = await Cli(null, "update", "--observe", replacement, "--id", "1");
                            }
                            published.Code.ShouldBe(0, published.Output + published.Error);
                            var duplicate = await Cli(null, "update", "--submit", replacement, "--id", "1");
                            Match(duplicate.Output).GetProperty("submission").GetGuid().ShouldBe(Match(published.Output).GetProperty("submission").GetGuid());
                            (await Cli(null, "update", "--re-review", review, "--review", Guid.NewGuid().ToString("D"), "--id", "1")).Code.ShouldBe(2);
                            Match((await Cli(null, "update", "--observe", review, "--id", "1")).Output).GetProperty("state").GetString().ShouldBe("ReviewRequired");
                            var afterReplacement = (await handle.Workspace.SnapshotAsync(default)).Value;
                            afterReplacement.Journal.Count(j => j.Status == OpStatus.Verified).ShouldBe(2);
                            afterReplacement.Items.Single().Fields[NativeProvider.Title].Text.ShouldBe("frozen from stdin");
                        }
                        return;
                    }
                    completed.Items.Single().Fields[NativeProvider.Title].Text.ShouldBe("frozen from stdin");
                    completed.RetainedItems.Length.ShouldBe(3);
                    completed.Journal.Count(j => j.Status == OpStatus.Verified).ShouldBe(2);
                    return;
                }
                var original = before.Journal.Single(j => j.Status == OpStatus.Applying);
                var remoteItem = (await handle.Workspace.ObserveItemsAsync([before.Items.Single().Key], default)).Value.Items.Single();
                remoteItem.Fields[NativeProvider.Title].Text.ShouldBe("frozen from stdin");
                casLosses = false;
                if (sameBootReceipt)
                {
                    await File.WriteAllTextAsync(Path.Combine(root, "continue-local"), "");
                    var watch = Stopwatch.StartNew();
                    while (!(await Cli(null, "update", "--find", "--id", "1")).Output.Contains("\"Complete\"", StringComparison.Ordinal))
                    {
                        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(6));
                        await Task.Delay(50);
                    }
                }
                else
                {
                    await Restart();
                    var resumed = await Cli(null, "update", "--observe", review, "--id", "1");
                    resumed.Code.ShouldBe(0, resumed.Error + resumed.Output);
                    Match(resumed.Output).GetProperty("submission").GetGuid().ShouldBe(saved.GetProperty("submission").GetGuid());
                }
                var after = (await handle.Workspace.SnapshotAsync(default)).Value;
                after.Journal.Single(j => j.Attempt == original.Attempt).Status.ShouldBe(OpStatus.Verified);
                after.Items.Single().Revision.ShouldBe(remoteItem.Revision);
                after.RetainedItems.Length.ShouldBe(3);
                return;
            }
            // Reject only the local transaction that would append a new authority acknowledgement.
            await MirrorSql("""
                CREATE TRIGGER reject_update_receipt BEFORE UPDATE ON core_snapshots
                WHEN length(replace(CAST(NEW.document AS TEXT),'authority:durable-sqlite-transaction',''))
                    -length(CAST(NEW.document AS TEXT)) < length(replace(CAST(OLD.document AS TEXT),'authority:durable-sqlite-transaction',''))
                    -length(CAST(OLD.document AS TEXT))
                BEGIN SELECT RAISE(ABORT,'fixture acknowledgement conflict'); END;
                """);
            if (deliveryConflict)
            {
                var interrupted = await Cli(null, "update", "--submit", review, "--id", "1");
                interrupted.Code.ShouldBe(1, interrupted.Error);
                var originalRevision = (await handle!.Workspace.ObserveItemsAsync([ItemKey.Remote(handle.Workspace.Connection.Provider,
                    handle.Workspace.Connection.ResourceScope, "1")], default)).Value.Items.Single();
                originalRevision.Fields[NativeProvider.Title].Text.ShouldBe("frozen from stdin");
                (await Cli(null, "update", NativeProvider.Title, "later intent", "--id", "1", "--local")).Code.ShouldBe(0);
                await Restart();
                await MirrorSql("DROP TRIGGER reject_update_receipt;");
                var conflict = await Cli(null, "update", "--observe", review, "--id", "1");
                Match(conflict.Output).GetProperty("state").GetString().ShouldBe("DeliveryConflict", conflict.Error);
                await Restart();
                var again = await Cli(null, "update", "--submit", review, "--id", "1");
                Match(again.Output).GetProperty("state").GetString().ShouldBe("DeliveryConflict");
                Match(again.Output).GetProperty("submission").GetGuid().ShouldBe(saved.GetProperty("submission").GetGuid());
                (await Cli(null, "update", "--re-review", review, "--review", Guid.NewGuid().ToString("D"), "--id", "1")).Code.ShouldBe(2);
                var state = (await handle.Workspace.SnapshotAsync(default)).Value;
                state.Items.Single().Revision.ShouldBe(originalRevision.Revision);
                state.Journal.Count(row => row.Status == OpStatus.Verified).ShouldBe(2);
                state.RetainedItems.Single().Fields[NativeProvider.Title].Text.ShouldBe("later intent");
                return;
            }
            // Lose the submitter's final reply immediately after the owner proves its binding.
            var definitionsPath = Path.Combine(home, "benches.db");
            await using (var db = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = definitionsPath, Pooling = false }.ToString()))
            {
                await db.OpenAsync();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE fixture_dispatches(attempt TEXT NOT NULL);
                    CREATE TRIGGER fixture_count_dispatch AFTER UPDATE OF dispatch ON update_actions
                    WHEN NEW.dispatch IS NOT NULL
                    BEGIN INSERT INTO fixture_dispatches VALUES(NEW.attempt); END;
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var run = await File.ReadAllLinesAsync(Path.Combine(home, "owner.run"));
            using (var pipe = new System.IO.Pipes.NamedPipeClientStream(".", CommandEndpoint.ExecutionPipe(Guid.Parse(id), Guid.Parse(run[0])),
                System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly))
            {
                await pipe.ConnectAsync(2000);
                await CommandProtocol.WriteAsync(pipe, FrameKind.Negotiate, OwnerFixtureSelection.Protocol);
                (await CommandProtocol.ReadAsync(pipe)).Kind.ShouldBe(FrameKind.Negotiate);
                var request = new CommandInvocation(2, ["update", "--submit", review, "--id", "1"], work, home, true);
                await CommandProtocol.WriteAsync(pipe, FrameKind.Invocation, JsonSerializer.Serialize(request, CommandWireJson.Default.CommandInvocation));
                (await CommandProtocol.ReadAsync(pipe)).Kind.ShouldBe(FrameKind.Bound);
            }
            await Parallel.ForEachAsync(Enumerable.Range(0, 100), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (index, _) =>
            {
                var duplicate = await Cli(null, "update", NativeProvider.Title, "frozen from stdin", "--id", index % 2 == 0 ? "1" : "01", "--review", review);
                duplicate.Code.ShouldBe(1, duplicate.Error);
                Match(duplicate.Output).GetProperty("submission").GetGuid().ShouldBe(saved.GetProperty("submission").GetGuid());
                Match(duplicate.Output).GetProperty("action").GetGuid().ShouldBe(saved.GetProperty("action").GetGuid());
            });
            var replay = await Cli(null, "update", NativeProvider.Title, "changed input", "--id", "1", "--review", review);
            replay.Code.ShouldBe(2);
            replay.Error.ShouldContain("different intent");
            var lateCancel = await Cli(null, "update", "--cancel", review, "--id", "1");
            lateCancel.Code.ShouldBe(1);
            Match(lateCancel.Output).GetProperty("state").GetString().ShouldNotBe("Cancelled");
            await Restart();
            var found = await Cli(null, "update", "--find", "--id", "1");
            found.Code.ShouldBe(1, found.Error);
            Match(found.Output).GetProperty("submission").GetGuid().ShouldBe(saved.GetProperty("submission").GetGuid());
            await MirrorSql("DROP TRIGGER reject_update_receipt;");
            var settled = await Cli(null, "update", "--observe", review, "--id", "1");
            settled.Code.ShouldBe(0, settled.Error);
            Match(settled.Output).GetProperty("state").GetString().ShouldBe("Complete");
            var snapshot = (await handle!.Workspace.SnapshotAsync(default)).Value;
            snapshot.Items.Single().Fields[NativeProvider.Title].Text.ShouldBe("frozen from stdin");
            snapshot.Journal.Count(j => j.Status == OpStatus.Verified).ShouldBe(2); // Seed plus the single update.
            var digest = snapshot.Plans.Single(p => p.Review?.Revision.ToString("D") == review).Digest;
            var attempt = snapshot.Journal.Single(j => j.Digest == digest).Attempt;
            await using (var db = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = definitionsPath, Pooling = false }.ToString()))
            {
                await db.OpenAsync();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT attempt FROM fixture_dispatches";
                using var reader = await command.ExecuteReaderAsync();
                (await reader.ReadAsync()).ShouldBeTrue();
                reader.GetString(0).ShouldBe(attempt.ToString("D"));
                (await reader.ReadAsync()).ShouldBeFalse();
            }
            await using (var authority = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = Path.Combine(home, "native-databases", "database-qualification.db"), Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                    Pooling = false }.ToString()))
            {
                await authority.OpenAsync();
                using var command = authority.CreateCommand();
                command.CommandText = "SELECT attempt,digest FROM native_effects WHERE seed IS NULL";
                using var reader = await command.ExecuteReaderAsync();
                (await reader.ReadAsync()).ShouldBeTrue();
                reader.GetString(0).ShouldBe(attempt.ToString("D"));
                reader.GetString(1).ShouldBe(digest);
                (await reader.ReadAsync()).ShouldBeFalse();
            }
            log.WriteLine("100 duplicates: one action, one submission, one native dispatch, one matching non-seed authority effect, two verified journal rows (seed + update).");
            var cancelled = Guid.NewGuid().ToString("D");
            await Cli(null, "update", NativeProvider.Title, "never sent", "--id", "1", "--review", cancelled, "--prepare");
            await Restart();
            var paused = await Cli(null, "update", "--submit", cancelled, "--id", "1");
            paused.Code.ShouldBe(1);
            Match(paused.Output).GetProperty("state").GetString().ShouldBe("Queued");
            Match((await Cli(null, "update", "--cancel", cancelled, "--id", "1")).Output).GetProperty("state").GetString().ShouldBe("Cancelled");
            var ambiguous = await Cli(null, "update", "--find", "--id", "1");
            ambiguous.Code.ShouldBe(1);
            ambiguous.Output.ShouldContain("\"ambiguous\":true");
            ambiguous.Output.ShouldNotContain("never sent");
            ambiguous.Output.ShouldNotContain("frozen from stdin");

            async Task MirrorSql(string sql)
            {
                using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(work, ".twig", "core.db")};Pooling=False");
                await db.OpenAsync();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }

            async Task Restart()
            {
                (await Cli(null, "server", "stop", "-o", "json")).Code.ShouldBe(0);
                await owner!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                owner.Dispose();
                owner = null;
                await StartOwner();
            }
            async Task StartOwner()
            {
                string[] arguments = ["--data-dir", home, "--port", port, "--https-certificate", certificate];
                if (desktopCanvas is not null) arguments = [.. arguments, "--canvas-root", desktopCanvas, "--publish-desktop-discovery"];
                owner = Run(server, false, arguments);
                var errors = ownerErrors = owner.StandardError.ReadToEndAsync();
                ownerOutput = owner.StandardOutput.ReadToEndAsync();
                var failure = "Missing owner run record.";
                for (var i = 0; i < 60; i++)
                {
                    if (owner.HasExited) throw new InvalidOperationException("Qualification owner exited: " + await errors);
                    if (File.Exists(Path.Combine(home, "owner.run")))
                    {
                        var probe = await Cli(null, "bench", "list", "-o", "json");
                        if (probe.Code == 0) return;
                        failure = probe.Error;
                    }
                    await Task.Delay(100);
                }
                owner.Kill(true);
                await owner.WaitForExitAsync();
                throw new TimeoutException("Owner pipe did not become ready: " + failure + " " + await errors);
            }
            Task<(int Code, string Output, string Error)> Cli(string? stdin, params string[] arguments) =>
                CliCore(stdin, arguments, isolatedDiscovery: false);

            async Task<(int Code, string Output, string Error)> CliCore(string? stdin, string[] arguments, bool isolatedDiscovery,
                bool staleFixture = false)
            {
                using var process = Run(cli, true, arguments, isolatedDiscovery, staleFixture);
                try
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    if (stdin is not null) await process.StandardInput.WriteAsync(stdin);
                    process.StandardInput.Close();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(50));
                    return (process.ExitCode, await output, await error);
                }
                finally { if (!process.HasExited) process.Kill(true); }
            }
            Process Run(string exe, bool input, string[] args, bool isolatedDiscovery = false, bool staleFixture = false)
            {
                var start = new ProcessStartInfo(exe) { UseShellExecute = false,
                    WorkingDirectory = typedRead && args is ["show", ..] ? root : work,
                    RedirectStandardInput = input, RedirectStandardError = true, RedirectStandardOutput = true };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                start.Environment["TWIG_USER_HOME"] = home;
                start.Environment["TWIG_SERVER_INSTALL_ROOT"] = root;
                start.Environment["TWIG_OWNER_FIXTURE_ID"] = staleFixture ? Guid.NewGuid().ToString("D") : id;
                if (isolatedDiscovery)
                    foreach (var key in new[] { "TWIG_OWNER_FIXTURE_ID", "TWIG_USER_HOME", "TWIG_SERVER_INSTALL_ROOT" })
                        start.Environment.Remove(key);
                if (concurrent && exe == server && remote is null) start.Environment["TWIG_TEST_PARK_ORIGINAL_REVIEW"] = review;
                if ((remote is not null || casLosses || create) && exe == server)
                {
                    start.Environment["DOTNET_STARTUP_HOOKS"] = typeof(OwnerUpdateProcessTests).Assembly.Location;
                    start.Environment["DOTNET_ADDITIONAL_DEPS"] = Path.ChangeExtension(typeof(OwnerUpdateProcessTests).Assembly.Location, ".deps.json");
                    start.Environment["TWIG_TEST_REMOTE_PROVIDER"] = remote ?? (create ? "create" : "cas");
                    if (late is not null || canvas && remote == "ado") start.Environment["TWIG_TEST_LATE_ACQUISITION"] = "1";
                    if (canvas) start.Environment["TWIG_TEST_REMOTE_SELECTORS"] = "1";
                    if (verifiedPlan) start.Environment["TWIG_TEST_VERIFIED_PLAN"] = "1";
                    if (remote is not null && create) start.Environment["TWIG_TEST_REMOTE_CREATE"] = "1";
                    if (begin) start.Environment["TWIG_TEST_RACE_BEGIN"] = "1";
                    if (drain) start.Environment["TWIG_TEST_NONCOOPERATIVE_RECEIPT"] = "1";
                }
                nativeIssuer?.AssertNoCredentialInLaunch(start);
                return Process.Start(start)!;
            }
        }
        finally
        {
            if (owner is not null)
            {
                if (owner.HasExited && owner.ExitCode != 0 && ownerErrors is not null)
                    log.WriteLine("Qualification owner exit {0}: {1}", owner.ExitCode, await ownerErrors);
                if (!owner.HasExited) owner.Kill(true);
                await owner.WaitForExitAsync();
                owner.Dispose();
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            github?.Dispose();
            Directory.Delete(root, true);
        }
    }

    private static JsonElement Match(string output)
    {
        using var json = JsonDocument.Parse(output);
        return json.RootElement.GetProperty("matches")[0].Clone();
    }
}
