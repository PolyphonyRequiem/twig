using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Twig.Server.Definitions;

internal static class BenchDefinitionRole
{
    internal static async Task<int> Run(string[] args)
    {
        if (args is not ["--bench-definitions", var configuration] || !Path.IsPathFullyQualified(configuration))
        {
            Console.Error.WriteLine("Usage: Twig.Server --bench-definitions <absolute configuration file>");
            return 2;
        }
        try
        {
            await using var file = File.OpenRead(configuration);
            if (file.Length > 128 * 1024)
                throw new InvalidDataException("Definition role configuration is too large.");
            var options = await JsonSerializer.DeserializeAsync(file, BenchDefinitionHost.Json.BenchRoleDocument);
            if (options is not { Port: > 0 and <= 65535, Database: { } database, CertificatePfx: { } certificatePath,
                    Actors: { } actors } || !Path.IsPathFullyQualified(certificatePath)
                || !IPAddress.TryParse(options.ListenAddress, out var address))
                throw new InvalidDataException("Supply an IP address, port, authority, absolute database and certificate paths, and admitted actors.");
            using var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath,
                Environment.GetEnvironmentVariable("TWIG_BENCH_DEFINITION_PFX_PASSWORD"));
            if (!certificate.HasPrivateKey)
                throw new InvalidDataException("The listener certificate requires a private key.");
            await using var app = BenchDefinitionHost.Build(new(address, options.Port), certificate, options.Authority, database, actors);
            await app.RunAsync();
            return 0;
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or CryptographicException or SqliteException or InvalidOperationException)
        {
            Console.Error.WriteLine("Bench definition role could not run. Check the configuration, certificate, listener, and definition store. "
                + $"Error: {error.GetType().Name}.");
            return 1;
        }
    }
}
