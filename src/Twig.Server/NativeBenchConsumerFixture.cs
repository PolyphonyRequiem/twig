using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Twig.Infrastructure.Config;
using Twig.Infrastructure.Services;
using Twig.Providers.Native;

namespace Twig.Server.Definitions;

internal sealed record NativeBenchConsumerConfiguration(Guid Authority, Guid Actor, string? Origin);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(NativeBenchConsumerConfiguration))]
internal sealed partial class NativeBenchConsumerJson : JsonSerializerContext;

internal static class NativeBenchConsumerFixture
{
    internal const string ConfigurationName = "native-bench-consumer.json";
    private const string TrustRootName = "native-bench-issuer.cer";

    internal static async Task<NativeBenchConsumer?> StartConfiguredAsync(string root, string home, bool nativeDesktop,
        IHostApplicationLifetime lifetime, CancellationToken ct)
    {
        var path = Path.Combine(home, ConfigurationName);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        if (!nativeDesktop || (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Native Bench consumption requires an explicit physical native desktop fixture configuration.");
        await using var settings = File.OpenRead(path);
        if (settings.Length > 4096)
            throw new InvalidDataException("The selected native Bench consumer configuration is too large.");
        var config = await JsonSerializer.DeserializeAsync(settings, NativeBenchConsumerJson.Default.NativeBenchConsumerConfiguration, ct);
        if (config is not { Authority: var authority, Actor: var actor, Origin: { } address } || authority == Guid.Empty
            || actor == Guid.Empty || !Uri.TryCreate(address, UriKind.Absolute, out var origin))
            throw new InvalidDataException("Configure the explicit native Bench issuer and actor.");

        var work = Path.Combine(root, "work");
        var metadata = Path.Combine(work, ".twig");
        var paths = TwigPaths.BuildPaths(metadata, new TwigConfiguration(), work);
        var workspaceConfig = await TwigConfiguration.LoadSplitAsync(paths, ct);
        var database = workspaceConfig.NativeDatabase;
        if (workspaceConfig.ResolveWorkItemProviderKind() != "twig" || !NativeDatabaseName.IsValid(database))
            throw new InvalidDataException("The selected fixture has no named native authority.");
        var parent = Path.Combine(home, "native-databases");
        var nativePath = Path.Combine(parent, $"database-{database}.db");
        if (File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint)
            || File.GetAttributes(nativePath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("The native authority must be physically owned by the selected fixture.");
        await using var marker = File.OpenRead(Path.Combine(metadata, CoreWorkspaceFactory.FileName));
        if (marker.Length > 4096)
            throw new InvalidDataException("The selected native workspace marker is invalid.");
        var recorded = await JsonSerializer.DeserializeAsync(marker, CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument, ct);
        if (recorded is not { Version: 1, Connection: { } connection } || recorded.DatabaseInstance == Guid.Empty
            || recorded.PrincipalId != connection.IdentityRef
            || !OwnerFixtureSelection.Same(recorded.DatabasePath, Path.Combine(metadata, "core.db")))
            throw new InvalidDataException("The selected fixture has no exact initialized native workspace.");
        using var rootCertificate = await ReadTrustRootAsync(home, ct);
        var started = await NativeBenchConsumer.StartAsync(new(actor, authority, origin, nativePath, connection, rootCertificate), lifetime, ct);
        return started.IsSuccess ? started.Value
            : throw new InvalidDataException("The configured native Bench consumer could not be admitted.");
    }

    private static async Task<X509Certificate2?> ReadTrustRootAsync(string home, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidDataException("The fixture trust root requires a Windows private directory.");
        var path = Path.Combine(home, TrustRootName);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("The fixture issuer root must be a physical public certificate.");
        await using var file = PrivateCommandDirectory.OpenUnlinkedWindowsPrivateFile(path);
        if (file.Length is < 1 or > 16 * 1024)
            throw new InvalidDataException("The fixture issuer root exceeds its input bound.");
        var bytes = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(bytes, ct);
        if (X509Certificate2.GetCertContentType(bytes) != X509ContentType.Cert)
            throw new InvalidDataException("The fixture issuer root must contain exactly a public certificate.");
        var certificate = X509CertificateLoader.LoadCertificate(bytes);
        if (bytes.AsSpan().SequenceEqual(certificate.RawData)) return certificate;
        certificate.Dispose();
        throw new InvalidDataException("The fixture issuer root must contain exactly one DER public certificate.");
    }
}
