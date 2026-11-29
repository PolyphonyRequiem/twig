using System.Net;
using System.Net.Http.Headers;
using System.IO.Pipes;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Twig.Core;
using Twig.Infrastructure.Auth;
using Twig.Infrastructure.Config;
using Twig.Infrastructure.Services;
using Twig.Providers.Native;
using Twig.Server.Definitions;
using Xunit;

namespace Twig.Server.Tests;

public sealed class BenchDefinitionHttpTests
{
    [Fact]
    public async Task RemoteConsumerConfirmsTheExactIssuerSnapshotForItsActor()
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        await using var app = await Start(root, authority);
        using var owner = Client(root, app, OwnerToken);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), $$"""
            {"name":"Private Bench","rules":[],"grants":[{"actor":"{{ViewerId:D}}","access":"read"}]}
            """);
        var (path, revision) = await Identity(created);
        var key = Key(authority, path);
        using var consumer = new RemoteBenchIssuer(new(app.Urls.Single()), authority, root.Certificate);
        var viewer = RequestCredential(ViewerId, ViewerToken, app, authority);

        var capture = await consumer.CaptureAsync(viewer, key, default);
        Assert.True(capture.IsSuccess);
        Assert.Equal(revision, capture.Value.Definition.Revision);
        Assert.Equal(OwnerId, capture.Value.Definition.Owner);
        var compared = await consumer.ConfirmAsync(viewer, capture.Value, default);
        Assert.True(compared.IsSuccess);
        Assert.Equal(BenchIssuerConfirmation.ExactIssuerSnapshot, compared.Value);
    }

    [Fact]
    public async Task NativeConsumerCompositionUsesItsConfiguredActorAndHostLifetime()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        var native = (await NativeAuthority.CreateAsync(Path.Combine(root.Path, "consumer.db"))).Value;
        var dispatches = 0;
        await using var issuingHost = await Start(root, authority, configure: app => app.Use(async (context, next) =>
        {
            Interlocked.Increment(ref dispatches);
            await next(context);
        }));
        using var owner = Client(root, issuingHost, OwnerToken);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), $$"""
            {"name":"Native Bench","rules":[{"effect":"include","kind":"all","provider":"twig","resourceScope":"{{native.Connection.ResourceScope}}"}]}
            """);
        var (path, revision) = await Identity(created);
        var key = Key(authority, path);
        var credential = RequestCredential(OwnerId, OwnerToken, issuingHost, authority);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var consumingHost = builder.Build();
        await consumingHost.StartAsync();
        var options = new NativeBenchConsumerOptions(OwnerId, authority, new(issuingHost.Urls.Single()),
            native.DatabasePath, native.Connection, root.Certificate);
        using var consumer = (await NativeBenchConsumer.StartAsync(options, consumingHost.Lifetime, default)).Value;
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);

        var before = Volatile.Read(ref dispatches);
        var forged = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.PrimarySid, native.Connection.IdentityRef)], "fake"));
        Assert.Equal(ErrorCode.PolicyViolation, (await consumer.CaptureAsync(forged, credential, key, [], default)).Error.Code);
        var another = RequestCredential(OtherId, OwnerToken, issuingHost, authority);
        Assert.Equal(ErrorCode.PolicyViolation, (await consumer.CaptureAsync(principal, another, key, [], default)).Error.Code);
        Assert.Equal(before, Volatile.Read(ref dispatches));
        var captured = await consumer.CaptureAsync(principal, credential, key, [], default);
        Assert.Equal(revision, captured.Value.DefinitionRevision);
        Assert.Empty(captured.Value.CandidateKeys);
        Assert.Equal(before + 2, Volatile.Read(ref dispatches));

        await issuingHost.StopAsync();
        Assert.Equal(ErrorCode.Unavailable, (await consumer.CaptureAsync(principal, credential, key, [], default)).Error.Code);
        await consumingHost.StopAsync();
        Assert.Equal(ErrorCode.PolicyViolation, (await consumer.CaptureAsync(principal, credential, key, [], default)).Error.Code);
    }

    [Theory]
    [InlineData("matching")]
    [InlineData("wrong-actor")]
    [InlineData("wrong-origin")]
    [InlineData("wrong-issuer")]
    [InlineData("malformed")]
    [InlineData("cross-scope")]
    [InlineData("shutdown")]
    [InlineData("not-configured")]
    [InlineData("anonymous-client")]
    [InlineData("expired")]
    [InlineData("state-drift")]
    public async Task OwnerPipeCarriesRequestScopedIssuerProofToTheNativeConsumer(string scenario)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        var native = (await NativeAuthority.CreateAsync(Path.Combine(root.Path, "pipe-native.db"))).Value;
        var gets = 0;
        var compares = 0;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var issuingHost = await Start(root, authority, configure: app => app.Use(async (context, next) =>
        {
            if (HttpMethods.IsGet(context.Request.Method)) Interlocked.Increment(ref gets);
            if (context.Request.Path.Value?.EndsWith("/release-check", StringComparison.Ordinal) == true)
            {
                Interlocked.Increment(ref compares);
                if (scenario == "state-drift")
                {
                    using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = native.DatabasePath, Pooling = false }.ToString());
                    db.Open();
                    using var mutation = db.CreateCommand();
                    mutation.CommandText = "INSERT INTO native_items(revision,title,description,state) VALUES ('r1','late','','Open');";
                    Assert.Equal(1, mutation.ExecuteNonQuery());
                }
                if (scenario == "shutdown")
                {
                    paused.TrySetResult();
                    await resume.Task.WaitAsync(context.RequestAborted);
                }
            }
            await next(context);
        }));
        using var owner = Client(root, issuingHost, OwnerToken);
        var scope = scenario == "cross-scope" ? $"twig://{Guid.NewGuid():D}" : native.Connection.ResourceScope;
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), $$"""
            {"name":"Native Bench","rules":[{"effect":"include","kind":"all","provider":"twig","resourceScope":"{{scope}}"}]}
            """);
        var (path, revision) = await Identity(created);
        var origin = new Uri(issuingHost.Urls.Single());
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        await using var consumingHost = builder.Build();
        using var consumer = (await NativeBenchConsumer.StartAsync(
            new(OwnerId, authority, origin, native.DatabasePath, native.Connection, root.Certificate), consumingHost.Lifetime, default)).Value;
        var boot = Guid.NewGuid();
        var name = $"twig-bench-pipe-{boot:N}";
        var endpoint = new OwnerCommandEndpoint(boot, root.Path, new Twig.Infrastructure.Services.UserBenchStore(Path.Combine(root.Path, "benches.db")));
        await using var listener = new CommandListener(name,
            (stream, ct) => endpoint.ServeAsync(stream, scenario == "not-configured" ? null : consumer, ct),
            consumingHost.Lifetime.ApplicationStopping);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, scenario == "anonymous-client"
                ? TokenImpersonationLevel.Anonymous : TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(deadline.Token);
        await CommandProtocol.WriteAsync(pipe, FrameKind.Negotiate, "local-execution-v2", deadline.Token);
        Assert.Equal((FrameKind.Negotiate, $"local-execution-v2/{boot:D}"), await CommandProtocol.ReadAsync(pipe, deadline.Token));
        var key = Key(authority, path);
        var request = new NativeBenchReadRequest(1, scenario == "wrong-issuer" ? Guid.NewGuid() : authority, key.Id,
            scenario == "wrong-actor" ? OtherId : OwnerId, scenario == "wrong-origin" ? "https://127.0.0.1:1/" : origin.AbsoluteUri, OwnerToken,
            scenario == "expired" ? DateTimeOffset.UtcNow.AddSeconds(-1) : DateTimeOffset.UtcNow.AddMinutes(2));
        var payload = JsonSerializer.Serialize(request, NativeBenchReadJson.Default.NativeBenchReadRequest);
        if (scenario == "malformed") payload = payload.Replace("\"version\":1", "\"version\":1,\"version\":1", StringComparison.Ordinal);
        await CommandProtocol.WriteAsync(pipe, FrameKind.NativeBenchRead, payload, deadline.Token);
        if (scenario == "shutdown")
        {
            try
            {
                await paused.Task.WaitAsync(deadline.Token);
                consumingHost.Lifetime.StopApplication();
                await Assert.ThrowsAnyAsync<IOException>(() => CommandProtocol.ReadAsync(pipe, deadline.Token));
                Assert.Equal(1, Volatile.Read(ref gets));
                Assert.Equal(1, Volatile.Read(ref compares));
            }
            finally { resume.TrySetResult(); }
            return;
        }

        var (kind, response) = await CommandProtocol.ReadAsync(pipe, deadline.Token);
        Assert.Equal(FrameKind.NativeBenchReadReply, kind);
        Assert.DoesNotContain(OwnerToken, response);
        var reply = NativeBenchReadWire.DecodeReply(response);
        if (scenario == "matching")
        {
            Assert.Equal("current", reply.Outcome);
            Assert.Equal(revision, reply.Capture?.Revision);
            Assert.Empty(reply.Capture!.Items);
        }
        else
        {
            Assert.Equal(scenario switch
            {
                "wrong-issuer" or "malformed" => "invalid-request",
                "cross-scope" => "unavailable",
                "state-drift" => "changed",
                _ => "denied"
            }, reply.Outcome);
            Assert.Null(reply.Capture);
        }
        Assert.Equal(scenario is "matching" or "cross-scope" or "state-drift" ? 1 : 0, Volatile.Read(ref gets));
        Assert.Equal(scenario is "matching" or "state-drift" ? 1 : 0, Volatile.Read(ref compares));
    }

    [Fact]
    public async Task IsolatedConsumerConfigurationUsesOnlyItsInitializedFixtureAndDoesNotAcceptCredentials()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TestDirectory();
        var home = Directory.CreateDirectory(Path.Combine(root.Path, "home")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "work")).FullName;
        var metadata = Directory.CreateDirectory(Path.Combine(work, ".twig")).FullName;
        const string database = "consumer-config";
        var settings = new TwigConfiguration { Provider = "twig", NativeDatabase = database };
        var paths = TwigPaths.BuildPaths(metadata, settings, work);
        await File.WriteAllTextAsync(Path.Combine(work, "twig.json"), $$"""{"provider":"twig","nativeDatabase":"{{database}}"}""");
        var initialized = await new CoreNativeWorkspaceHost(paths, new ConnectionBindingService(home), database)
            .InitializeAsync(Path.Combine(metadata, "core.db"), default, effects: null);
        Assert.True(initialized.IsSuccess);
        await using var app = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] }).Build();
        Assert.Null(await NativeBenchConsumerFixture.StartConfiguredAsync(root.Path, home, true, app.Lifetime, default));
        var config = Path.Combine(home, NativeBenchConsumerFixture.ConfigurationName);
        await File.WriteAllTextAsync(config, $$"""{"authority":"{{Guid.NewGuid():D}}","actor":"{{OwnerId:D}}","origin":"https://127.0.0.1:12345/"}""");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeBenchConsumerFixture.StartConfiguredAsync(root.Path, home, false, app.Lifetime, default));
        using (var started = await NativeBenchConsumerFixture.StartConfiguredAsync(root.Path, home, true, app.Lifetime, default))
        {
            Assert.NotNull(started);
            Assert.Equal(initialized.Value.Source.Connection.ResourceScope, started.ResourceScope);
        }
        await File.WriteAllTextAsync(config, $$"""{"authority":"{{Guid.NewGuid():D}}","actor":"{{OwnerId:D}}","origin":"https://127.0.0.1:12345/","bearer":"not-permitted"}""");
        await Assert.ThrowsAsync<JsonException>(() =>
            NativeBenchConsumerFixture.StartConfiguredAsync(root.Path, home, true, app.Lifetime, default));
        SqliteConnection.ClearAllPools();
    }

    [Theory]
    [InlineData("stable")]
    [InlineData("revoked")]
    [InlineData("shutdown")]
    [InlineData("store-aba")]
    public async Task OwnedNativeRouteBracketsTheRealIssuerCompare(string change)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        var native = (await NativeAuthority.CreateAsync(Path.Combine(root.Path, "native.db"))).Value;
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await Start(root, authority, configure: peer => peer.Use(async (context, next) =>
        {
            if (context.Request.Path.Value?.EndsWith("/release-check", StringComparison.Ordinal) == true)
            {
                dispatch.TrySetResult();
                await resume.Task.WaitAsync(context.RequestAborted);
            }
            await next(context);
        }));
        using var owner = Client(root, app, OwnerToken);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), $$"""
            {"name":"Native Bench","rules":[{"effect":"include","kind":"all","provider":"twig","resourceScope":"{{native.Connection.ResourceScope}}"}]}
            """);
        var (path, _) = await Identity(created);
        using var issuer = new RemoteBenchIssuer(new(app.Urls.Single()), authority, root.Certificate);
        var credential = RequestCredential(OwnerId, OwnerToken, app, authority);
        using var stop = new CancellationTokenSource();
        using var route = (await OwnedNativeBenchRoute.AdmitAsync(OwnerId, native.DatabasePath, native.Connection, stop.Token)).Value;
        var capture = (await issuer.CaptureAsync(credential, Key(authority, path), default)).Value;
        var check = route.CheckIssuerSnapshotAsync(issuer, credential, capture, default);
        try
        {
            await dispatch.Task.WaitAsync(TimeSpan.FromSeconds(5));
            switch (change)
            {
                case "stable": break;
                case "revoked": route.Dispose(); break;
                case "shutdown": stop.Cancel(); break;
                case "store-aba":
                    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = native.DatabasePath, Pooling = false }.ToString()))
                    {
                        db.Open();
                        using var command = db.CreateCommand();
                        command.CommandText = "UPDATE native_source SET principal='withdrawn';";
                        Assert.Equal(1, command.ExecuteNonQuery());
                        command.CommandText = "UPDATE native_source SET principal=$principal;";
                        command.Parameters.AddWithValue("$principal", native.Connection.IdentityRef);
                        Assert.Equal(1, command.ExecuteNonQuery());
                    }
                    break;
                default: throw new InvalidOperationException("Unexpected scenario.");
            }
        }
        finally { resume.TrySetResult(); }
        var result = await check;
        if (change == "stable") Assert.Equal(OwnedNativeIssuerEvidence.StableNativeHandle, result.Value);
        else Assert.Equal(change == "store-aba" ? ErrorCode.Conflict : ErrorCode.PolicyViolation, result.Error.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnedNativeRouteDoesNotAdoptAMissingOrCopiedAuthority(bool copy)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        var native = (await NativeAuthority.CreateAsync(Path.Combine(root.Path, "native.db"))).Value;
        var dispatches = 0;
        await using var app = await Start(root, authority, configure: peer => peer.Use(async (context, next) =>
        {
            if (context.Request.Path.Value?.EndsWith("/release-check", StringComparison.Ordinal) == true)
                Interlocked.Increment(ref dispatches);
            await next(context);
        }));
        using var owner = Client(root, app, OwnerToken);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), $$"""
            {"name":"Native Bench","rules":[{"effect":"include","kind":"all","provider":"twig","resourceScope":"{{native.Connection.ResourceScope}}"}]}
            """);
        var (path, _) = await Identity(created);
        using var issuer = new RemoteBenchIssuer(new(app.Urls.Single()), authority, root.Certificate);
        var credential = RequestCredential(OwnerId, OwnerToken, app, authority);
        using var route = (await OwnedNativeBenchRoute.AdmitAsync(OwnerId, native.DatabasePath, native.Connection, default)).Value;
        var capture = (await issuer.CaptureAsync(credential, Key(authority, path), default)).Value;

        var displaced = native.DatabasePath + ".held";
        File.Move(native.DatabasePath, displaced);
        if (copy) File.Copy(displaced, native.DatabasePath);
        var result = await route.CheckIssuerSnapshotAsync(issuer, credential, capture, default);

        Assert.Equal(copy ? ErrorCode.Conflict : ErrorCode.StorageUnavailable, result.Error.Code);
        Assert.Equal(0, Volatile.Read(ref dispatches));
    }

    [Theory]
    [InlineData("stable")]
    [InlineData("content-changed")]
    [InlineData("wrong-scope")]
    [InlineData("unsupported-selector")]
    [InlineData("malformed-id")]
    [InlineData("malformed-revision")]
    public async Task NativeMembershipCaptureUsesTheWitnessedStoreAndExactScope(string scenario)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        var native = (await NativeAuthority.CreateAsync(Path.Combine(root.Path, "capture.db"))).Value;
        ExecuteNative("INSERT INTO native_items(revision,title,description,state) VALUES ('r1','one','','Open'),('r2','two','','Open'),('r3','three','','Open');");
        if (scenario == "malformed-id") ExecuteNative("UPDATE native_items SET id=-1 WHERE id=2;");
        if (scenario == "malformed-revision") ExecuteNative("UPDATE native_items SET revision=' ' WHERE id=2;");
        var dispatches = 0;
        await using var app = await Start(root, authority, configure: peer => peer.Use(async (context, next) =>
        {
            if (context.Request.Path.Value?.EndsWith("/release-check", StringComparison.Ordinal) == true)
            {
                Interlocked.Increment(ref dispatches);
                if (scenario == "content-changed") ExecuteNative("UPDATE native_items SET title='changed',revision='r4' WHERE id=1;");
            }
            await next(context);
        }));
        using var owner = Client(root, app, OwnerToken);
        var scope = native.Connection.ResourceScope;
        var rules = scenario switch
        {
            "wrong-scope" => $$"""[{"effect":"include","kind":"all","provider":"twig","resourceScope":"twig://{{Guid.NewGuid():D}}"}]""",
            "unsupported-selector" => $$"""[{"effect":"include","kind":"saved-query","provider":"ado","resourceScope":"{{Guid.NewGuid():D}}","target":"{{Guid.NewGuid():D}}"}]""",
            _ => $$"""[{"effect":"exclude","kind":"pin","target":"2","provider":"twig","resourceScope":"{{scope}}"},{"effect":"include","kind":"all","provider":"twig","resourceScope":"{{scope}}"}]"""
        };
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), $$"""{"name":"Native Bench","rules":{{rules}}}""");
        var (path, revision) = await Identity(created);
        using var issuer = new RemoteBenchIssuer(new(app.Urls.Single()), authority, root.Certificate);
        var credential = RequestCredential(OwnerId, OwnerToken, app, authority);
        using var route = (await OwnedNativeBenchRoute.AdmitAsync(OwnerId, native.DatabasePath, native.Connection, default)).Value;
        var capture = (await issuer.CaptureAsync(credential, Key(authority, path), default)).Value;
        var exclude = BenchRule.Parse(new("exclude", "twig", scope, "pin", "3"));

        var result = await route.CaptureMembershipAsync(issuer, credential, capture, [exclude], default);

        if (scenario == "stable")
        {
            Assert.Equal(revision, result.Value.DefinitionRevision);
            Assert.Equal(ItemKey.Remote(native.Connection.Provider, scope, "1"), Assert.Single(result.Value.CandidateKeys));
        }
        else
        {
            Assert.False(result.IsSuccess);
            Assert.Equal(scenario switch
            {
                "content-changed" => ErrorCode.Conflict,
                "malformed-id" or "malformed-revision" => ErrorCode.Partial,
                _ => ErrorCode.Unsupported
            }, result.Error.Code);
        }
        Assert.Equal(scenario is "stable" or "content-changed" ? 1 : 0, Volatile.Read(ref dispatches));

        void ExecuteNative(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = native.DatabasePath, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            Assert.True(command.ExecuteNonQuery() > 0);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemoteConsumerDoesNotDispatchABearerToTheWrongAudience(bool wrongAuthority)
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        var dispatches = 0;
        await using var app = await Start(root, authority, configure: peer => peer.Use(async (context, next) =>
        {
            Interlocked.Increment(ref dispatches);
            await next(context);
        }));
        await using var other = await Start(root, Guid.NewGuid());
        using var owner = Client(root, app, OwnerToken);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), """{"name":"Private Bench","rules":[]}""");
        var (path, _) = await Identity(created);
        var key = Key(authority, path);
        using var consumer = new RemoteBenchIssuer(new(app.Urls.Single()), authority, root.Certificate);
        var correct = RequestCredential(OwnerId, OwnerToken, app, authority);
        var capture = (await consumer.CaptureAsync(correct, key, default)).Value;
        var mismatched = RequestCredential(OwnerId, OwnerToken, wrongAuthority ? app : other,
            wrongAuthority ? Guid.NewGuid() : authority);
        var before = Volatile.Read(ref dispatches);

        Assert.Equal(ErrorCode.PolicyViolation, (await consumer.CaptureAsync(mismatched, key, default)).Error.Code);
        Assert.Equal(ErrorCode.PolicyViolation, (await consumer.ConfirmAsync(mismatched, capture, default)).Error.Code);
        Assert.Equal(before, Volatile.Read(ref dispatches));
        Assert.True((await consumer.ConfirmAsync(correct, capture, default)).IsSuccess);
        Assert.Equal(before + 1, Volatile.Read(ref dispatches));
    }

    [Fact]
    public async Task RemoteConsumerRefusesChangedExpiredDeniedAndDiscontinuedCaptures()
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        await using var app = await Start(root, authority);
        var origin = new Uri(app.Urls.Single());
        using var consumer = new RemoteBenchIssuer(origin, authority, root.Certificate);
        using var owner = Client(root, app, OwnerToken);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), """{"name":"Private Bench","rules":[]}""");
        var (path, revision) = await Identity(created);
        var key = Key(authority, path);
        var credential = RequestCredential(OwnerId, OwnerToken, app, authority);
        var captured = (await consumer.CaptureAsync(credential, key, default)).Value;
        var wrongActor = await consumer.CaptureAsync(RequestCredential(ViewerId, OwnerToken, app, authority), key, default);
        Assert.Equal(ErrorCode.PolicyViolation, wrongActor.Error.Code);
        var denied = await consumer.ConfirmAsync(new(OwnerId, authority, origin, OtherToken, credential.ExpiresAt), captured, default);
        Assert.Equal(ErrorCode.NotFound, denied.Error.Code);
        var expired = await consumer.ConfirmAsync(new(OwnerId, authority, origin, OwnerToken, DateTimeOffset.UtcNow.AddSeconds(-1)), captured, default);
        Assert.Equal(ErrorCode.PolicyViolation, expired.Error.Code);
        var wrongIssuer = await consumer.CaptureAsync(credential, key with { Authority = Guid.NewGuid() }, default);
        Assert.Equal(ErrorCode.InvalidInput, wrongIssuer.Error.Code);

        using var edited = await Send(owner, HttpMethod.Put, path, $$"""{"revision":"{{revision}}","name":"Edited","rules":[]}""");
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal(ErrorCode.Conflict, (await consumer.ConfirmAsync(credential, captured, default)).Error.Code);
        var preRestart = (await consumer.CaptureAsync(credential, key, default)).Value;
        await app.StopAsync();
        Assert.Equal(ErrorCode.Unavailable, (await consumer.ConfirmAsync(credential, preRestart, default)).Error.Code);

        await using var restarted = await Start(root, authority, port: origin.Port);
        Assert.Equal(ErrorCode.Conflict, (await consumer.ConfirmAsync(credential, preRestart, default)).Error.Code);
        var fresh = (await consumer.CaptureAsync(credential, key, default)).Value;
        Assert.True((await consumer.ConfirmAsync(credential, fresh, default)).IsSuccess);
        await using var anotherOrigin = await Start(root, authority);
        using var wrongOrigin = new RemoteBenchIssuer(new(anotherOrigin.Urls.Single()), authority, root.Certificate);
        Assert.Equal(ErrorCode.PolicyViolation, (await wrongOrigin.ConfirmAsync(credential, fresh, default)).Error.Code);
        using var untrusted = new RemoteBenchIssuer(origin, authority);
        Assert.Equal(ErrorCode.Unavailable, (await untrusted.CaptureAsync(credential, key, default)).Error.Code);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("malformed")]
    [InlineData("redirect")]
    public async Task RemoteConsumerRejectsInvalidActorEvidenceAndRedirects(string invalid)
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        var key = new BenchKey(authority, Guid.NewGuid());
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0,
            endpoint => endpoint.UseHttps(root.Certificate)));
        await using var peer = builder.Build();
        var redirected = false;
        peer.MapGet("/redirected", () => { redirected = true; return Results.Ok(); });
        peer.MapGet($"{AuthorityPath(authority)}/{key.Id:D}", (HttpContext context) =>
        {
            if (invalid == "redirect") return Results.Redirect("/redirected");
            if (invalid != "missing")
                context.Response.Headers[BenchDefinitionHost.ActorHeader] =
                    invalid == "duplicate" ? new Microsoft.Extensions.Primitives.StringValues([OwnerId.ToString("D"), OwnerId.ToString("D")])
                    : invalid == "malformed" ? "not-an-actor" : OwnerId.ToString("D");
            context.Response.Headers[WitnessHeader] = new string('a', 64);
            return Results.Text($$"""{"authority":"{{authority:D}}","id":"{{key.Id:D}}","owner":"{{OwnerId:D}}","revision":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","name":"Example","rules":[]}""",
                "application/json");
        });
        await peer.StartAsync();
        using var consumer = new RemoteBenchIssuer(new(peer.Urls.Single()), authority, root.Certificate);

        var result = await consumer.CaptureAsync(RequestCredential(OwnerId, OwnerToken, peer, authority), key, default);

        Assert.Equal(ErrorCode.Partial, result.Error.Code);
        Assert.False(redirected);
    }

    [Fact]
    public async Task ExactDefinitionReleaseCheckReturnsOnlyAnAcknowledgement()
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        await using var app = await Start(root, authority);
        using var owner = Client(root, app, OwnerToken);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), """{"name":"Private Bench","rules":[]}""");
        var (path, _) = await Identity(created);

        using var read = await owner.GetAsync(path);
        using var checkedRelease = await CheckRelease(owner, path, ReleaseWitness(read));

        Assert.Equal(HttpStatusCode.NoContent, checkedRelease.StatusCode);
        Assert.Empty(await checkedRelease.Content.ReadAsStringAsync());
        Assert.True(checkedRelease.Headers.CacheControl?.NoStore);

        using var malformed = await CheckRelease(owner, path, "*");
        await AssertReleaseRefused(malformed, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ReleaseCheckRequiresTheSameActorAndCurrentAcl()
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        await using var app = await Start(root, authority);
        using var owner = Client(root, app, OwnerToken);
        using var viewer = Client(root, app, ViewerToken);
        using var other = Client(root, app, OtherToken);
        using var anonymous = Client(root, app);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), $$"""
            {"name":"Private Bench","rules":[],"grants":[{"actor":"{{ViewerId:D}}","access":"read"},{"actor":"{{OtherId:D}}","access":"read"}]}
            """);
        var (path, _) = await Identity(created);
        using var viewed = await viewer.GetAsync(path);
        var witness = ReleaseWitness(viewed);
        using var wrongActor = await CheckRelease(other, path, witness);
        await AssertReleaseRefused(wrongActor, HttpStatusCode.Conflict);
        using var unauthenticated = await CheckRelease(anonymous, path, witness);
        await AssertReleaseRefused(unauthenticated, HttpStatusCode.Unauthorized);

        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = DatabasePath(root, authority), Pooling = false }.ToString()))
        {
            db.Open();
            using var revoke = db.CreateCommand();
            revoke.CommandText = "DELETE FROM grants WHERE definition=$id AND actor=$actor;";
            revoke.Parameters.AddWithValue("$id", path[(path.LastIndexOf('/') + 1)..]);
            revoke.Parameters.AddWithValue("$actor", ViewerId.ToString("D"));
            Assert.Equal(1, revoke.ExecuteNonQuery());
        }
        using var withdrawn = await CheckRelease(viewer, path, witness);
        await AssertReleaseRefused(withdrawn, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ReleaseCheckRejectsAStaleRevisionEvenIfTheDefinitionContentIsRestored()
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        await using var app = await Start(root, authority);
        using var owner = Client(root, app, OwnerToken);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), """{"name":"Private Bench","rules":[]}""");
        var (path, revision) = await Identity(created);
        using var read = await owner.GetAsync(path);
        var witness = ReleaseWitness(read);
        using var edit = await Send(owner, HttpMethod.Put, path, $$"""{"revision":"{{revision}}","name":"Edited","rules":[]}""");
        var (_, editedRevision) = await Identity(edit);
        using var restore = await Send(owner, HttpMethod.Put, path, $$"""{"revision":"{{editedRevision}}","name":"Private Bench","rules":[]}""");
        var (_, restoredRevision) = await Identity(restore);
        Assert.NotEqual(revision, restoredRevision);

        using var stale = await CheckRelease(owner, path, witness);
        await AssertReleaseRefused(stale, HttpStatusCode.Conflict);
        using var another = await Send(owner, HttpMethod.Post, AuthorityPath(authority), """{"name":"Private Bench","rules":[]}""");
        var (anotherPath, _) = await Identity(another);
        using var wrongKey = await CheckRelease(owner, anotherPath, witness);
        await AssertReleaseRefused(wrongKey, HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task ReleaseCheckRefusesOldEvidenceAfterRestartAndRefusesUnavailableStorage()
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        await using var app = await Start(root, authority);
        using var owner = Client(root, app, OwnerToken);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), """{"name":"Private Bench","rules":[]}""");
        var (path, revision) = await Identity(created);
        using var read = await owner.GetAsync(path);
        var witness = ReleaseWitness(read);
        var database = DatabasePath(root, authority);
        File.Move(database, database + ".held");
        try
        {
            using var unavailable = await CheckRelease(owner, path, witness);
            await AssertReleaseRefused(unavailable, HttpStatusCode.ServiceUnavailable);
            Assert.False(File.Exists(database));
        }
        finally
        {
            File.Move(database + ".held", database);
        }

        await app.StopAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => CheckRelease(owner, path, witness));
        await using var restarted = await Start(root, authority);
        using var reconnected = Client(root, restarted, OwnerToken);
        using var unchanged = await reconnected.GetAsync(path);
        Assert.Equal((path, revision), await Identity(unchanged));
        using var stale = await CheckRelease(reconnected, path, witness);
        await AssertReleaseRefused(stale, HttpStatusCode.Conflict);
        using var fresh = await CheckRelease(reconnected, path, ReleaseWitness(unchanged));
        Assert.Equal(HttpStatusCode.NoContent, fresh.StatusCode);

        await restarted.StopAsync();
        await using var withoutActor = await Start(root, authority, includeOwner: false);
        using var revoked = Client(root, withoutActor, OwnerToken);
        using var denied = await CheckRelease(revoked, path, ReleaseWitness(unchanged));
        await AssertReleaseRefused(denied, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ReleaseCheckRefusesWhenIssuerStorageCannotBeReadWithinItsBudget()
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        await using var app = await Start(root, authority);
        using var owner = Client(root, app, OwnerToken);
        owner.Timeout = TimeSpan.FromSeconds(10);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), """{"name":"Private Bench","rules":[]}""");
        var (path, _) = await Identity(created);
        using var read = await owner.GetAsync(path);
        var witness = ReleaseWitness(read);

        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = DatabasePath(root, authority), Pooling = false }.ToString()))
        {
            db.Open();
            using var block = db.CreateCommand();
            block.CommandText = "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE;";
            block.ExecuteNonQuery();
            block.CommandText = "SELECT count(*) FROM definitions;";
            Assert.Equal(1L, block.ExecuteScalar());
            using var refused = await CheckRelease(owner, path, witness);
            await AssertReleaseRefused(refused, HttpStatusCode.ServiceUnavailable);
            block.CommandText = "ROLLBACK;";
            block.ExecuteNonQuery();
        }

        using var accessible = await CheckRelease(owner, path, witness);
        Assert.Equal(HttpStatusCode.NoContent, accessible.StatusCode);
    }

    [Fact]
    public async Task KnowingAKeyDoesNotGrantAccessToAPrivateDefinition()
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        await using var app = await Start(root, authority);
        using var owner = Client(root, app, OwnerToken);
        using var other = Client(root, app, OtherToken);
        using var anonymous = Client(root, app);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), """{"name":"Today","rules":[]}""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var (path, _) = await Identity(created);

        using var ownRead = await owner.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, ownRead.StatusCode);
        using var deniedRead = await other.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, deniedRead.StatusCode);
        Assert.DoesNotContain("Today", await deniedRead.Content.ReadAsStringAsync());
        using var anonymousRead = await anonymous.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousRead.StatusCode);
        using var anonymousCreate = await Send(anonymous, HttpMethod.Post, AuthorityPath(authority), """{"name":"Today","rules":[]}""");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousCreate.StatusCode);
    }

    [Fact]
    public async Task SameNamedDefinitionsKeepTheirIssuersAndOnlyOneConcurrentEditWins()
    {
        using var root = new TestDirectory();
        var localAuthority = Guid.NewGuid();
        var sharedAuthority = Guid.NewGuid();
        await using var localApp = await Start(root, localAuthority);
        await using var sharedApp = await Start(root, sharedAuthority);
        using var local = Client(root, localApp, OwnerToken);
        using var owner = Client(root, sharedApp, OwnerToken);
        using var editor = Client(root, sharedApp, OtherToken);
        using var viewer = Client(root, sharedApp, ViewerToken);
        using var localDefinition = await Send(local, HttpMethod.Post, AuthorityPath(localAuthority), """{"name":"Today","rules":[]}""");
        using var sharedDefinition = await Send(owner, HttpMethod.Post, AuthorityPath(sharedAuthority), $$"""
            {"name":"Today","rules":[],"grants":[{"actor":"{{OtherId:D}}","access":"edit"},{"actor":"{{ViewerId:D}}","access":"read"}]}
            """);
        Assert.Equal(HttpStatusCode.Created, sharedDefinition.StatusCode);
        var (localPath, _) = await Identity(localDefinition);
        var (sharedPath, revision) = await Identity(sharedDefinition);
        Assert.StartsWith($"{Collection}/{localAuthority:D}/", localPath);
        Assert.StartsWith($"{Collection}/{sharedAuthority:D}/", sharedPath);
        using var wrongIssuer = await local.GetAsync(sharedPath);
        Assert.Equal(HttpStatusCode.NotFound, wrongIssuer.StatusCode);
        using var read = await viewer.GetAsync(sharedPath);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        string Edit(string name) => $$"""{"revision":"{{revision}}","name":"{{name}}","rules":[]}""";
        using var denied = await Send(viewer, HttpMethod.Put, sharedPath, Edit("Forbidden"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        var changes = await Task.WhenAll(Send(editor, HttpMethod.Put, sharedPath, Edit("First")),
            Send(owner, HttpMethod.Put, sharedPath, Edit("Second")));
        using var first = changes[0];
        using var second = changes[1];
        var winner = Assert.Single(changes, result => result.StatusCode == HttpStatusCode.OK);
        Assert.Single(changes, result => result.StatusCode == HttpStatusCode.Conflict);
        var (winnerPath, winnerRevision) = await Identity(winner);
        Assert.Equal(sharedPath, winnerPath);
        Assert.NotEqual(revision, winnerRevision);
        using var staleCopy = await Send(viewer, HttpMethod.Post, sharedPath + "/copy",
            $$"""{"revision":"{{revision}}","name":"Fork"}""");
        Assert.Equal(HttpStatusCode.Conflict, staleCopy.StatusCode);
        using var copied = await Send(viewer, HttpMethod.Post, sharedPath + "/copy",
            $$"""{"revision":"{{winnerRevision}}","name":"Fork"}""");
        Assert.Equal(HttpStatusCode.Created, copied.StatusCode);
        var (copyPath, _) = await Identity(copied);
        Assert.NotEqual(sharedPath, copyPath);
        using var privateCopy = await editor.GetAsync(copyPath);
        Assert.Equal(HttpStatusCode.NotFound, privateCopy.StatusCode);

        await sharedApp.StopAsync();
        await using var restarted = await Start(root, sharedAuthority);
        using var reader = Client(root, restarted, ViewerToken);
        using var retained = await reader.GetAsync(sharedPath);
        Assert.Equal((sharedPath, winnerRevision), await Identity(retained));
    }

    [Fact]
    public async Task RulesAcceptOnlyPortableSelectorsAndRejectExactOpposition()
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        await using var app = await Start(root, authority);
        using var owner = Client(root, app, OwnerToken);
        const string scope = "e8f9438e-254a-4737-91ca-459a4359a6f1";
        const string pin = $$"""{"effect":"include","kind":"pin","provider":"ado","resourceScope":"{{scope}}","target":"47"}""";
        const string all = $$"""{"effect":"include","kind":"all","provider":"ado","resourceScope":"{{scope}}"}""";
        const string savedQuery = $$"""{"effect":"exclude","kind":"saved-query","provider":"ado","resourceScope":"{{scope}}","target":"ddd592d7-ae73-443a-bbc6-267a864ac636"}""";
        var excludedPin = pin.Replace("include", "exclude");
        string Body(string rules) => $$"""{"name":"Today","rules":[{{rules}}]}""";
        using var opposed = await Send(owner, HttpMethod.Post, AuthorityPath(authority), Body($"{pin},{excludedPin}"));
        Assert.Equal(HttpStatusCode.BadRequest, opposed.StatusCode);

        foreach (var invalid in new[]
        {
            pin.Replace("\"47\"", "\"047\""), pin.Replace("\"47\"", "\"seed:47\""),
            pin.Replace(scope, "private-connection"), pin.Replace("\"target\"", "\"connection\""),
            pin.Replace("\"target\"", "\"credential\""), pin.Replace("\"pin\"", "\"seed\""),
            pin.Replace("\"target\":\"47\"", "\"target\":\"47\",\"target\":\"48\""), "null"
        })
        {
            using var refused = await Send(owner, HttpMethod.Post, AuthorityPath(authority), Body(invalid));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), Body($"{all},{excludedPin},{savedQuery}"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var (path, revision) = await Identity(created);
        using var read = JsonDocument.Parse(await owner.GetStringAsync(path));
        var rules = read.RootElement.GetProperty("rules");
        Assert.Equal(new[] { "all", "pin", "saved-query" }, rules.EnumerateArray().Select(rule => rule.GetProperty("kind").GetString()));
        Assert.Equal("47", rules[1].GetProperty("target").GetString());

        using var wrongType = await owner.PutAsync(path, new StringContent("""{"name":"Ignored"}"""));
        Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);
        var newPin = pin.Replace("\"47\"", "\"48\"");
        using var edited = await Send(owner, HttpMethod.Put, path,
            $$"""{"revision":"{{revision}}","name":"Today","rules":[{{newPin}}]}""");
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        var (samePath, newRevision) = await Identity(edited);
        Assert.Equal(path, samePath);
        Assert.NotEqual(revision, newRevision);
        using var updated = JsonDocument.Parse(await owner.GetStringAsync(path));
        Assert.Equal("48", Assert.Single(updated.RootElement.GetProperty("rules").EnumerateArray()).GetProperty("target").GetString());
    }

    [Fact]
    public async Task AnUnavailableAuthorityDoesNotQueueTheEdit()
    {
        using var root = new TestDirectory();
        var authority = Guid.NewGuid();
        await using var app = await Start(root, authority);
        using var owner = Client(root, app, OwnerToken);
        using var created = await Send(owner, HttpMethod.Post, AuthorityPath(authority), """{"name":"Today","rules":[]}""");
        var (path, revision) = await Identity(created);
        var database = Path.Combine(root.Path, $"{authority:D}.db");
        File.Move(database, database + ".held");
        try
        {
            using var refused = await Send(owner, HttpMethod.Put, path,
                $$"""{"revision":"{{revision}}","name":"Unapplied","rules":[]}""");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.False(File.Exists(database));
        }
        finally
        {
            File.Move(database + ".held", database);
        }
        using var current = await owner.GetAsync(path);
        Assert.Equal((path, revision), await Identity(current));
        Assert.Contains("Today", await current.Content.ReadAsStringAsync());

        using var disconnected = Client(root, app, OwnerToken);
        await app.StopAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => Send(disconnected, HttpMethod.Put, path,
            $$"""{"revision":"{{revision}}","name":"Offline","rules":[]}"""));
        await using var restarted = await Start(root, authority);
        using var reconnected = Client(root, restarted, OwnerToken);
        using var unchanged = await reconnected.GetAsync(path);
        Assert.Equal((path, revision), await Identity(unchanged));
    }

    private const string Collection = "/api/v1/bench-definitions";
    private static BenchKey Key(Guid authority, string path) => new(authority, Guid.Parse(path[(path.LastIndexOf('/') + 1)..]));
    private static BenchIssuerRequestCredential RequestCredential(Guid actor, string token, WebApplication issuer, Guid authority) =>
        new(actor, authority, new(issuer.Urls.Single()), token, DateTimeOffset.UtcNow.AddMinutes(2));
    private const string WitnessHeader = "Twig-Definition-Witness";
    private static string ReleaseWitness(HttpResponseMessage response) =>
        Assert.Single(response.Headers.GetValues(WitnessHeader));

    private static async Task<HttpResponseMessage> CheckRelease(HttpClient client, string path, string witness)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path + "/release-check");
        request.Headers.Add(WitnessHeader, witness);
        return await client.SendAsync(request);
    }

    private static async Task AssertReleaseRefused(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.False(response.Headers.Contains(WitnessHeader));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "code", "message" }, json.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.DoesNotContain("Private Bench", json.RootElement.GetRawText());
    }
    private static string AuthorityPath(Guid authority) => $"{Collection}/{authority:D}";
    private static readonly string OwnerToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private static readonly string OtherToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private static readonly string ViewerToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly Guid OtherId = Guid.NewGuid();
    private static readonly Guid ViewerId = Guid.NewGuid();

    private static string DatabasePath(TestDirectory root, Guid authority) => Path.Combine(root.Path, $"{authority:D}.db");

    private static async Task<WebApplication> Start(TestDirectory root, Guid authority, bool includeOwner = true, int port = 0,
        Action<WebApplication>? configure = null)
    {
        var app = BenchDefinitionHost.Build(new(IPAddress.Loopback, port), root.Certificate, authority,
            DatabasePath(root, authority), includeOwner
                ? [new(OwnerId, Digest(OwnerToken)), new(OtherId, Digest(OtherToken)), new(ViewerId, Digest(ViewerToken))]
                : [new(OtherId, Digest(OtherToken)), new(ViewerId, Digest(ViewerToken))]);
        configure?.Invoke(app);
        await app.StartAsync();
        return app;
    }

    private static string Digest(string token) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    private static HttpClient Client(TestDirectory root, WebApplication app, string? token = null)
    {
        var fingerprint = root.Certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, _) =>
                peer?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint
        }) { BaseAddress = new(app.Urls.Single()) };
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string body) =>
        client.SendAsync(new(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    private static async Task<(string Path, string Revision)> Identity(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var value = json.RootElement;
        return ($"{Collection}/{value.GetProperty("authority").GetGuid():D}/{value.GetProperty("id").GetGuid():D}",
            value.GetProperty("revision").GetString() ?? throw new InvalidDataException("Revision missing."));
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("twig-definition-");
        public string Path => directory.FullName;
        public X509Certificate2 Certificate { get; } = MakeCertificate();

        private static X509Certificate2 MakeCertificate()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var name = new SubjectAlternativeNameBuilder();
            name.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(name.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
        }

        public void Dispose()
        {
            Certificate.Dispose();
            directory.Delete(recursive: true);
        }
    }
}
