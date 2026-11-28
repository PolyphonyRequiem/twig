using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Bench.Application;
using Bench.Infrastructure;
using Twig.Server;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Twig.Infrastructure.Services;
using Xunit;

namespace Twig.Server.Tests;

public sealed class CanvasPackageTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "twig-package-" + Guid.NewGuid().ToString("N"));
    public CanvasPackageTests() => Directory.CreateDirectory(root);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Windows_api_origin_serves_only_an_explicit_package_to_the_owner(bool configurePackage)
    {
        if (!OperatingSystem.IsWindows()) return;

        var assets = Path.Combine(root, "canvas");
        if (configurePackage) Select(assets, new string('a', 40), "configured Canvas", includeEntry: true);
        var looseFiles = Directory.CreateDirectory(Path.Combine(root, "loose")).FullName;
        File.WriteAllText(Path.Combine(looseFiles, "native-index.html"), "unverified file");
        var gateway = new NativeSourceGateway();
        var adapter = new NativeSourceAdapter(Path.Combine(root, "evidence"), gateway, new CatalogChanges());
        var panel = new NativePanel(new UserBenchStore(Path.Combine(root, "user", "benches.db")), gateway, adapter);
        var sessions = new ViewSessions(Path.Combine(root, "presentation"));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var key = RSA.Create(2048);
        using var generated = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null,
            X509KeyStorageFlags.UserKeySet);
        await using var app = NativeBenchHost.Build(new(port, root, WebRoot: looseFiles, Certificate: certificate,
            WindowsSignIn: true, CanvasInstallRoot: configurePackage ? assets : null), panel, sessions);
        await app.StartAsync();
        using var anonymous = Client(false);

        foreach (var path in new[] { "/", "/canvas", "/app.js", "/canvas-entry.js", "/vendor/purify.es.mjs" })
        {
            using var response = await anonymous.GetAsync(path);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            response.Headers.WwwAuthenticate.Select(challenge => challenge.Scheme).ShouldContain("Negotiate");
            (await response.Content.ReadAsStringAsync()).ShouldNotContain("configured Canvas");
        }

        using var owner = Client(true);
        using var page = await owner.GetAsync("/canvas");
        if (configurePackage)
        {
            page.StatusCode.ShouldBe(HttpStatusCode.OK);
            page.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("connect-src 'self'");
            (await page.Content.ReadAsStringAsync()).ShouldBe("configured Canvas");
            (await owner.GetStringAsync("/app.js")).ShouldBe("configured Canvas");
            using var entry = await owner.GetAsync("/canvas-entry.js");
            entry.StatusCode.ShouldBe(HttpStatusCode.OK);
            entry.Content.Headers.ContentType?.MediaType.ShouldBe("text/javascript");
            (await entry.Content.ReadAsStringAsync()).ShouldBe("configured Canvas");
        }
        else
        {
            page.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await page.Content.ReadAsStringAsync()).ShouldNotContain("unverified file");
        }
        using var status = await owner.GetAsync("/api/v1/owner-status");
        status.StatusCode.ShouldBe(HttpStatusCode.OK);

        HttpClient Client(bool credentials) => new(new HttpClientHandler
        {
            UseDefaultCredentials = credentials, UseProxy = false, AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, _) => peer?.Thumbprint == certificate.Thumbprint
        }) { BaseAddress = new($"https://localhost:{port}"), Timeout = TimeSpan.FromSeconds(15) };
    }

    [Fact]
    public async Task Server_without_canvas_keeps_api_and_views_alive_across_compatible_asset_switch()
    {
        var assets = Path.Combine(root, "canvas");
        var changes = new CatalogChanges();
        var gateway = new NativeSourceGateway();
        var adapter = new NativeSourceAdapter(Path.Combine(root, "evidence"), gateway, changes);
        var panel = new NativePanel(new UserBenchStore(Path.Combine(root, "user", "benches.db")), gateway, adapter);
        var sessions = new ViewSessions(Path.Combine(root, "presentation"));
        await using var app = NativeBenchHost.Build(new(0, root, CanvasInstallRoot: assets), panel, sessions, changes);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        (await client.GetAsync("/")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/v1/status")).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/canvas-views")
            { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Twig-Bench", "1");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var view = await response.Content.ReadAsStringAsync();
        using var registration = JsonDocument.Parse(view);
        var pair = sessions.ConnectOwner((await panel.ListAsync(default)).Value.InstanceId,
            registration.RootElement.GetProperty("viewId").GetGuid(), Guid.NewGuid());
        client.DefaultRequestHeaders.Authorization = new("Bearer", pair.ContentCapability);
        var sessionPath = $"/api/v1/views/{pair.ViewId:D}/session";
        var state = await client.GetStringAsync(sessionPath);
        Select(assets, new string('a', 40), "first");
        (await client.GetStringAsync("/")).ShouldBe("first");
        (await client.GetAsync("/canvas-entry.js")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        Select(assets, new string('b', 40), "second");
        (await client.GetStringAsync("/")).ShouldBe("second");
        (await client.GetStringAsync(sessionPath)).ShouldBe(state);
        (await client.GetAsync("/api/v1/status")).StatusCode.ShouldBe(HttpStatusCode.OK);
        File.AppendAllText(Path.Combine(assets, "versions", new string('b', 40), "wwwroot", "native-index.html"), "tampered");
        (await client.GetAsync("/")).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync("/api/v1/status")).StatusCode.ShouldBe(HttpStatusCode.OK);
        File.Delete(Path.Combine(assets, "versions", new string('b', 40), "wwwroot", "native-index.html"));
        (await client.GetAsync("/")).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        await app.StopAsync();
    }

    [Theory]
    [InlineData("protocol")]
    [InlineData("extra")]
    [InlineData("traversal")]
    [InlineData("license")]
    [InlineData("hash")]
    public void Package_rejects_incompatible_incomplete_or_unlisted_content(string fault)
    {
        Select(root, new string('c', 40), "content");
        Encoding.UTF8.GetString(CanvasAssets.Read(root, "native-index.html").Bytes).ShouldBe("content");
        Select(root, new string('c', 40), "content", fault);
        Should.Throw<InvalidDataException>(() => CanvasAssets.Read(root, "native-index.html"));
    }

    private static void Select(string installation, string version, string text, string? fault = null, bool includeEntry = false)
    {
        var package = Path.Combine(installation, "versions", version);
        var entries = new List<(string Path, string Hash)>();
        var files = includeEntry ? CanvasAssets.RequiredFiles.Append(@"wwwroot\canvas-entry.js") : CanvasAssets.RequiredFiles;
        foreach (var file in files)
        {
            var path = Path.Combine(package, file.Replace('\\', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            if (fault == "license" && file == @"licenses\marked.LICENSE") continue;
            entries.Add((file, Hash(File.ReadAllBytes(path))));
        }
        if (fault == "extra") File.WriteAllText(Path.Combine(package, "unlisted.txt"), "not admitted");
        if (fault == "traversal") entries.Add((@"wwwroot\..\outside", new string('A', 64)));
        var manifest = Path.Combine(package, "assets.json");
        using (var stream = File.Create(manifest))
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("application", CanvasAssets.Application);
            writer.WriteNumber("schema", 1);
            writer.WriteString("version", version);
            writer.WriteString("protocol", fault == "protocol" ? "future-incompatible" : CanvasAssets.Protocol);
            writer.WriteStartArray("files");
            foreach (var entry in entries)
            {
                writer.WriteStartObject();
                writer.WriteString("path", entry.Path);
                writer.WriteString("sha256", fault == "hash" ? new string('0', 64) : entry.Hash);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        using var pointer = File.Create(Path.Combine(installation, "current.json"));
        using var output = new Utf8JsonWriter(pointer);
        output.WriteStartObject();
        output.WriteString("application", CanvasAssets.Application);
        output.WriteNumber("schema", 2);
        output.WriteString("version", version);
        output.WriteString("manifestHash", Hash(File.ReadAllBytes(manifest)));
        output.WriteString("hostManifestHash", new string('A', 64));
        output.WriteEndObject();
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public void Dispose() => Directory.Delete(root, true);
}
