using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Twig.Server;

namespace Twig;

internal static class DesktopDiscovery
{
    internal const string SelectionHeader = "X-Twig-Desktop-Selection";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(21);
    internal static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Twig.OwnerFixtures", "desktop-discovery-v1");
    internal static string RecordPath(string selection) => Path.Combine(DirectoryPath, selection + ".lease");

    [SupportedOSPlatform("windows")]
    internal static FileStream Publish(OwnerFixtureSelection fixture, Guid server, Guid boot)
    {
        if (!fixture.NativeDesktop || server == Guid.Empty || boot == Guid.Empty
            || !OwnerFixtureSelection.Same(Path.GetFileName(fixture.Root), server.ToString("D")))
            throw new InvalidDataException("Only a matching native desktop owner can register discovery.");
        _ = PrivateCommandDirectory.Open(DirectoryPath);
        var lease = new FileStream(RecordPath(fixture.SelectionId), FileMode.CreateNew, FileAccess.Write,
            FileShare.Read, 4096, FileOptions.DeleteOnClose);
        try
        {
            lease.Write(Encoding.ASCII.GetBytes(FormattableString.Invariant(
                $"{fixture.Port}\n{fixture.Certificate}\n{server:D}\n{boot:D}\n{DateTimeOffset.UtcNow.Add(Lifetime).ToUnixTimeSeconds()}\n")));
            lease.Flush();
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal static async Task<string> DiscoverAsync(string selection)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Native desktop discovery requires Windows.");
        var lease = Read(selection);
        using var handler = new SocketsHttpHandler
        {
            Credentials = CredentialCache.DefaultCredentials,
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, peer, _, errors) =>
                    errors == SslPolicyErrors.None && OwnerFixtureSelection.Same(peer?.GetCertHashString(), lease.Certificate)
            },
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, lease.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 4096 };
        using var reply = await client.GetAsync($"https://localhost:{lease.Port}/api/v1/owner-status");
        if (reply.StatusCode != HttpStatusCode.OK || !reply.Headers.TryGetValues(SelectionHeader, out var values)
            || !values.SequenceEqual([selection], StringComparer.Ordinal))
            throw new InvalidDataException("The listener did not confirm the registered desktop selection.");
        using var status = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync());
        var owner = status.RootElement;
        if (owner.GetProperty("protocol").GetString() != CanvasAssets.Protocol
            || owner.GetProperty("desktopDeveloperMode").GetString() != OwnerFixtureSelection.DesktopMode
            || !owner.GetProperty("canvasDefaultDeny").GetBoolean()
            || owner.GetProperty("serverId").GetGuid() != lease.Server
            || owner.GetProperty("executionSession").GetString() != $"{OwnerFixtureSelection.Protocol}/{lease.Boot:D}"
            || Read(selection) != lease)
            throw new InvalidDataException("The registered desktop owner changed or did not match.");
        return OwnerFixtureSelection.FormatEndpoint(lease.Port, lease.Certificate, selection, lease.Server, lease.Boot);
    }

    private sealed record Registration(int Port, string Certificate, Guid Server, Guid Boot, long Expires);

    [SupportedOSPlatform("windows")]
    private static Registration Read(string selection)
    {
        _ = PrivateCommandDirectory.Open(DirectoryPath, create: false);
        var path = RecordPath(selection);
        if (!File.Exists(path)) throw new InvalidDataException("No registration matches the selected desktop owner.");
        PrivateCommandDirectory.RequireWindowsPrivateFile(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > 256) throw new InvalidDataException("Invalid desktop discovery registration.");
        using var reader = new BinaryReader(file);
        var now = DateTimeOffset.UtcNow;
        if (Encoding.ASCII.GetString(reader.ReadBytes(257)).ReplaceLineEndings("\n").Split('\n')
            is not [var portText, var pin, var serverText, var bootText, var expiryText, ""]
            || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535 or 443
            || pin.Length != 40 || !pin.All(char.IsAsciiHexDigit)
            || !Guid.TryParseExact(serverText, "D", out var server) || server == Guid.Empty
            || !Guid.TryParseExact(bootText, "D", out var boot) || boot == Guid.Empty
            || !long.TryParse(expiryText, NumberStyles.None, CultureInfo.InvariantCulture, out var expires)
            || expires <= now.ToUnixTimeSeconds() || expires > now.Add(Lifetime).ToUnixTimeSeconds())
            throw new InvalidDataException("Invalid or expired desktop discovery registration.");
        return new(port, pin, server, boot, expires);
    }
}
