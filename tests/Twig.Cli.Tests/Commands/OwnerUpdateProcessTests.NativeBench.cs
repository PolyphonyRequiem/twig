using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Shouldly;
using Twig.Core;

namespace Twig.Cli.Tests.Commands;

public sealed partial class OwnerUpdateProcessTests
{
    [QualificationFact, SupportedOSPlatform("windows")]
    public Task NativeOwnerAndIssuerProcessesExchangeOnlyScopedBenchCandidates() =>
        RunOwnerScenario(false, desktop: true, pairedNativeBench: true);

    [QualificationFact, SupportedOSPlatform("windows")]
    public Task NativeOwnerProcessRefusesAnIssuerWithoutItsConfiguredTrustRoot() =>
        RunOwnerScenario(false, desktop: true, pairedNativeBench: true, trustPairedIssuer: false);

    private sealed class PairedNativeIssuer(Process process, Task<string> stdout, Task<string> stderr,
        Guid authority, Guid actor, Uri origin, string token, string scope, Guid allowed, Guid denied, Guid outside, bool trusted)
        : IAsyncDisposable
    {
        private const string Collection = "/api/v1/bench-definitions/";

        internal static async Task<PairedNativeIssuer> StartAsync(string root, string home, string server, Connection connection, bool trusted)
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, "paired-issuer")).FullName;
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var pfx = Path.Combine(directory, "issuer.pfx");
            await File.WriteAllBytesAsync(pfx, certificate.Export(X509ContentType.Pfx));
            if (trusted)
                await File.WriteAllBytesAsync(Path.Combine(home, "native-bench-issuer.cer"), certificate.Export(X509ContentType.Cert));

            var authority = Guid.NewGuid();
            var actor = Guid.NewGuid();
            var operatorId = Guid.NewGuid();
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var operatorToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            var origin = new Uri($"https://localhost:{port}/");
            var issuerSettings = Path.Combine(directory, "issuer.json");
            await File.WriteAllTextAsync(issuerSettings, JsonSerializer.Serialize(new
            {
                authority, listenAddress = "127.0.0.1", port, database = Path.Combine(directory, "issuer.db"),
                certificatePfx = pfx, actors = new[]
                {
                    new { actor = operatorId, tokenHash = Digest(operatorToken) },
                    new { actor, tokenHash = Digest(token) }
                }
            }));
            await File.WriteAllTextAsync(Path.Combine(home, "native-bench-consumer.json"),
                JsonSerializer.Serialize(new { authority, actor, origin = origin.AbsoluteUri }));

            var start = new ProcessStartInfo(server)
            {
                WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("--bench-definitions");
            start.ArgumentList.Add(issuerSettings);
            start.Environment.Remove("TWIG_BENCH_DEFINITION_PFX_PASSWORD");
            start.ArgumentList.ShouldNotContain(token);
            start.Environment.Values.Any(value => value?.Contains(token, StringComparison.Ordinal) == true).ShouldBeFalse();
            var process = Process.Start(start) ?? throw new InvalidOperationException("The definition issuer did not start.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                using var handler = new SocketsHttpHandler
                {
                    UseProxy = false, AllowAutoRedirect = false,
                    SslOptions = new SslClientAuthenticationOptions
                    {
                        CertificateChainPolicy = new X509ChainPolicy
                        {
                            TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { certificate }
                        }
                    }
                };
                using var client = new HttpClient(handler) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(2) };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", operatorToken);
                using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (true)
                {
                    if (process.HasExited) throw new InvalidOperationException("The definition issuer exited during startup.");
                    try
                    {
                        using var probe = await client.GetAsync($"{Collection}{authority:D}/{Guid.NewGuid():D}", ready.Token);
                        probe.StatusCode.ShouldBe(HttpStatusCode.NotFound);
                        break;
                    }
                    catch (HttpRequestException) when (!ready.IsCancellationRequested)
                    {
                        await Task.Delay(100, ready.Token);
                    }
                }
                var accepted = await Create(connection.ResourceScope, grant: true);
                var refused = await Create(connection.ResourceScope, grant: false);
                var wrongScope = await Create($"twig://{Guid.NewGuid():D}", grant: true);
                return new(process, stdout, stderr, authority, actor, origin, token, connection.ResourceScope,
                    accepted, refused, wrongScope, trusted);

                async Task<Guid> Create(string resource, bool grant)
                {
                    using var body = new StringContent(JsonSerializer.Serialize(new
                    {
                        name = "Synthetic Bench",
                        rules = new[] { new { effect = "include", kind = "all", provider = "twig", resourceScope = resource } },
                        grants = grant ? new[] { new { actor, access = "read" } } : []
                    }), Encoding.UTF8, "application/json");
                    using var response = await client.PostAsync($"{Collection}{authority:D}", body, ready.Token);
                    response.StatusCode.ShouldBe(HttpStatusCode.Created);
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ready.Token));
                    return json.RootElement.GetProperty("id").GetGuid();
                }
            }
            catch
            {
                await StopAsync(process);
                process.Dispose();
                throw;
            }
        }

        internal Task CheckConsumerAsync(string id, string root, string home) => WithSelectedOwnerAsync(id, root, home, async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var captured = await ServerCommandClient.ReadNativeBenchAsync(Request(allowed), deadline.Token);
            if (!trusted)
            {
                captured.Outcome.ShouldBe("unavailable");
                captured.Capture.ShouldBeNull();
                return;
            }
            captured.Outcome.ShouldBe("current");
            captured.Capture.ShouldNotBeNull().ResourceScope.ShouldBe(scope);
            captured.Capture.Items.ShouldBe(["1"]);
            var refusal = await ServerCommandClient.ReadNativeBenchAsync(Request(denied), deadline.Token);
            refusal.Outcome.ShouldBe("not-found");
            refusal.Capture.ShouldBeNull();
            var crossScope = await ServerCommandClient.ReadNativeBenchAsync(Request(outside), deadline.Token);
            crossScope.Outcome.ShouldBe("unavailable");
            crossScope.Capture.ShouldBeNull();
            var expired = await ServerCommandClient.ReadNativeBenchAsync(Request(allowed, DateTimeOffset.UtcNow.AddSeconds(-1)), deadline.Token);
            expired.Outcome.ShouldBe("denied");
            expired.Capture.ShouldBeNull();
            await StopAsync(process);
            var unavailable = await ServerCommandClient.ReadNativeBenchAsync(Request(allowed), deadline.Token);
            unavailable.Outcome.ShouldBe("unavailable");
            unavailable.Capture.ShouldBeNull();
        });

        internal async Task CheckStoppedAsync(string id, string root, string home, string output, string errors)
        {
            await WithSelectedOwnerAsync(id, root, home, async () =>
                await Should.ThrowAsync<ArgumentException>(() => ServerCommandClient.ReadNativeBenchAsync(Request(allowed), default)));
            await StopAsync(process);
            process.HasExited.ShouldBeTrue();
            output.Contains(token, StringComparison.Ordinal).ShouldBeFalse();
            errors.Contains(token, StringComparison.Ordinal).ShouldBeFalse();
            (await stdout).Contains(token, StringComparison.Ordinal).ShouldBeFalse();
            (await stderr).Contains(token, StringComparison.Ordinal).ShouldBeFalse();
            var secretBytes = Encoding.ASCII.GetBytes(token);
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var buffer = new MemoryStream();
                await file.CopyToAsync(buffer);
                buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)).IndexOf(secretBytes).ShouldBe(-1);
            }
        }

        internal void AssertNoCredentialInLaunch(ProcessStartInfo start)
        {
            start.ArgumentList.Any(value => value.Contains(token, StringComparison.Ordinal)).ShouldBeFalse();
            start.Environment.Values.Any(value => value?.Contains(token, StringComparison.Ordinal) == true).ShouldBeFalse();
        }

        private NativeBenchReadRequest Request(Guid bench, DateTimeOffset? expiresAt = null) => new(1, authority, bench, actor, origin.AbsoluteUri,
            token, expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(2));

        private static async Task WithSelectedOwnerAsync(string id, string root, string home, Func<Task> run)
        {
            (string Name, string Value)[] variables =
                [("TWIG_OWNER_FIXTURE_ID", id), ("TWIG_SERVER_INSTALL_ROOT", root), ("TWIG_USER_HOME", home)];
            var saved = variables.Select(variable => Environment.GetEnvironmentVariable(variable.Name)).ToArray();
            try
            {
                foreach (var (name, value) in variables) Environment.SetEnvironmentVariable(name, value);
                await run();
            }
            finally
            {
                for (var index = 0; index < variables.Length; index++)
                    Environment.SetEnvironmentVariable(variables[index].Name, saved[index]);
            }
        }

        private static string Digest(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

        private static async Task StopAsync(Process process)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            try { await StopAsync(process); }
            finally { process.Dispose(); }
        }
    }
}
