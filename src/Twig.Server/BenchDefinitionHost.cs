using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Twig.Core;

namespace Twig.Server.Definitions;

internal static class BenchDefinitionHost
{
    internal const string Collection = "/api/v1/bench-definitions";
    internal const string WitnessHeader = "Twig-Definition-Witness";
    internal const string ActorHeader = "Twig-Definition-Actor";
    internal static BenchDefinitionJson Json { get; } = new(new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        MaxDepth = 16
    });

    internal static WebApplication Build(IPEndPoint listen, X509Certificate2 certificate, Guid authority,
        string database, BenchActorDocument?[] actors)
    {
        var credentials = ParseActors(actors);
        var admittedActors = credentials.Select(credential => credential.Actor).ToHashSet();
        var incarnationKey = RandomNumberGenerator.GetBytes(32);
        var store = new BenchDefinitionStore(database, authority);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(listen, endpoint => endpoint.UseHttps(certificate));
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 512 * 1024;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
        });
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (!context.Request.IsHttps)
            {
                await Fail(context, 403, "TlsRequired", "Bench definition requests require HTTPS.");
                return;
            }
            try { await next(context); }
            catch (Exception error) when (!context.Response.HasStarted
                && error is JsonException or BadHttpRequestException or ArgumentException)
            {
                await Fail(context, 400, "InvalidInput", "Invalid Bench definition request.");
            }
            catch (Exception error) when (!context.Response.HasStarted
                && error is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException)
            {
                app.Logger.LogError(error, "Bench definition storage is unavailable.");
                await Fail(context, 503, "Unavailable", "The definition authority is unavailable.");
            }
        });
        var group = app.MapGroup(Collection);
        group.AddEndpointFilter(async (request, next) =>
        {
            var context = request.HttpContext;
            var actor = Authenticate(context.Request, credentials);
            if (actor == Guid.Empty)
            {
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return Problem(401, "Unauthenticated", "An admitted definition actor is required.");
            }
            if (context.Request.QueryString.HasValue)
                return Problem(400, "InvalidInput", "Definition requests do not accept a query string.");
            context.Items[typeof(BenchActorDocument)] = actor;
            return await next(request);
        });
        group.MapPost("/{issuer:guid}", async (HttpContext context, Guid issuer) =>
        {
            if (issuer != store.Authority) return NotFound();
            var body = await ReadBody(context, Json.BenchCreateDocument);
            var content = BenchContent.Parse(body.Name, body.Rules);
            var actor = Actor(context);
            var grants = ParseGrants(body.Grants ?? [], admittedActors, actor);
            context.RequestAborted.ThrowIfCancellationRequested();
            return Created(context, store.Create(actor, content, grants));
        });
        group.MapGet("/{issuer:guid}/{id:guid}", (HttpContext context, Guid issuer, Guid id) =>
        {
            var actor = Actor(context);
            if (issuer != store.Authority || store.Read(actor, id) is not { } definition) return NotFound();
            context.Response.Headers[WitnessHeader] = Convert.ToHexStringLower(Witness(actor, issuer, id, definition.Revision));
            context.Response.Headers[ActorHeader] = actor.ToString("D");
            return Definition(definition);
        });
        group.MapPost("/{issuer:guid}/{id:guid}/release-check", (HttpContext context, Guid issuer, Guid id) =>
        {
            if (context.Features.Get<IHttpRequestBodyDetectionFeature>() is { CanHaveBody: true }
                || !context.Request.Headers.TryGetValue(WitnessHeader, out var supplied)
                || supplied.Count != 1 || supplied[0] is not { } token || !IsHex(token, 64))
                return Problem(400, "InvalidInput", "Supply exactly one definition witness and no body.");
            var actor = Actor(context);
            context.RequestAborted.ThrowIfCancellationRequested();
            if (issuer != store.Authority || store.ReadReleaseRevision(actor, id) is not { } revision) return NotFound();
            context.RequestAborted.ThrowIfCancellationRequested();
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(token), Witness(actor, issuer, id, revision)))
                return Problem(409, "DefinitionChanged", "The captured definition could not be confirmed.");
            context.Response.Headers[ActorHeader] = actor.ToString("D");
            return TypedResults.NoContent();
        });
        group.MapPut("/{issuer:guid}/{id:guid}", async (HttpContext context, Guid issuer, Guid id) =>
        {
            if (issuer != store.Authority) return NotFound();
            var body = await ReadBody(context, Json.BenchEditDocument);
            if (body.Revision is not { } revision || !IsHex(revision, 32))
                throw new ArgumentException("A captured definition revision is required.");
            var content = BenchContent.Parse(body.Name, body.Rules);
            context.RequestAborted.ThrowIfCancellationRequested();
            var result = store.Edit(Actor(context), id, revision, content);
            return result.IsSuccess ? Definition(result.Value) : Refusal(result.Error);
        });
        group.MapPost("/{issuer:guid}/{id:guid}/copy", async (HttpContext context, Guid issuer, Guid id) =>
        {
            if (issuer != store.Authority) return NotFound();
            var body = await ReadBody(context, Json.BenchCopyDocument);
            if (body.Revision is not { } revision || !IsHex(revision, 32))
                throw new ArgumentException("A captured definition revision is required.");
            var name = BenchContent.ParseName(body.Name);
            context.RequestAborted.ThrowIfCancellationRequested();
            var result = store.Copy(Actor(context), id, revision, name);
            return result.IsSuccess ? Created(context, result.Value) : Refusal(result.Error);
        });
        return app;

        byte[] Witness(Guid actor, Guid issuer, Guid id, string revision)
        {
            if (!IsHex(revision, 32)) throw new InvalidDataException("A Bench revision did not match its store contract.");
            return HMACSHA256.HashData(incarnationKey, Encoding.ASCII.GetBytes($"{actor:N}:{issuer:N}:{id:N}:{revision}"));
        }
    }

    private static async Task<T> ReadBody<T>(HttpContext context, JsonTypeInfo<T> type)
        where T : class
    {
        if (!context.Request.HasJsonContentType())
            throw new ArgumentException("Supply an application/json body.");
        return await context.Request.ReadFromJsonAsync(type, context.RequestAborted)
            ?? throw new ArgumentException("A Bench request body is required.");
    }

    private static List<BenchGrant> ParseGrants(BenchGrantDocument?[] grants, HashSet<Guid> admitted, Guid owner)
    {
        if (grants.Length > 255) throw new ArgumentException("Too many definition grants.");
        var seen = new HashSet<Guid> { owner };
        var parsed = new List<BenchGrant>();
        foreach (var grant in grants)
        {
            if (grant is null || !admitted.Contains(grant.Actor) || !seen.Add(grant.Actor))
                throw new ArgumentException("Each grant must name a distinct admitted actor other than the owner.");
            parsed.Add(grant.Access switch
            {
                "read" => new(grant.Actor, false),
                "edit" => new(grant.Actor, true),
                _ => throw new ArgumentException("A grant must explicitly authorize read or edit.")
            });
        }
        return parsed;
    }

    private static (Guid Actor, byte[] Hash)[] ParseActors(BenchActorDocument?[] actors)
    {
        if (actors.Length is < 1 or > 256
            || actors.Any(document => document is null || document.Actor == Guid.Empty || !IsHex(document.TokenHash, 64)))
            throw new ArgumentException("Supply valid authority actor UUIDs and SHA-256 token hashes.");
        var grants = actors.OfType<BenchActorDocument>().ToArray();
        if (grants.Select(document => document.Actor).Distinct().Count() != grants.Length
            || grants.Select(document => document.TokenHash).Distinct().Count() != grants.Length)
            throw new ArgumentException("Authority actor UUIDs and token hashes must be unique.");
        return grants.Select(document => (document.Actor, Convert.FromHexString(document.TokenHash
            ?? throw new ArgumentException("Missing actor token hash.")))).ToArray();
    }

    private static Guid Authenticate(HttpRequest request, (Guid Actor, byte[] Hash)[] credentials)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header)
            || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            || header.Parameter is not { } token || !IsHex(token, 64))
            return Guid.Empty;
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(token));
        var actor = Guid.Empty;
        foreach (var credential in credentials)
            if (CryptographicOperations.FixedTimeEquals(hash, credential.Hash)) actor = credential.Actor;
        return actor;
    }

    private static bool IsHex(string? value, int length) =>
        value is not null && value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static Guid Actor(HttpContext context) => context.Items[typeof(BenchActorDocument)] is Guid actor
        ? actor : throw new InvalidOperationException("Definition actor admission did not run.");

    private static IResult Created(HttpContext context, BenchDefinition definition)
    {
        context.Response.Headers.Location = $"{Collection}/{definition.Authority:D}/{definition.Id:D}";
        return TypedResults.Json(definition.ToDocument(), Json.BenchDefinitionDocument, statusCode: 201);
    }

    private static IResult Definition(BenchDefinition definition) =>
        TypedResults.Json(definition.ToDocument(), Json.BenchDefinitionDocument);
    private static IResult NotFound() => Problem(404, "NotFound", "No accessible Bench matches the key.");
    private static IResult Refusal(Error error) => error.Code switch
    {
        ErrorCode.NotFound => NotFound(),
        ErrorCode.Conflict => Problem(409, "Conflict", error.Message),
        _ => throw new InvalidOperationException("Unexpected Bench store outcome.")
    };
    private static IResult Problem(int status, string code, string message) =>
        TypedResults.Json(new BenchDefinitionFailure(code, message), Json.BenchDefinitionFailure, statusCode: status);
    private static Task Fail(HttpContext context, int status, string code, string message) =>
        Problem(status, code, message).ExecuteAsync(context);
}
