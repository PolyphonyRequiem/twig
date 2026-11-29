using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Twig.Core;

namespace Twig.Server.Definitions;

internal sealed class BenchIssuerRequestCredential(Guid actor, Guid authority, Uri origin, string bearer, DateTimeOffset expiresAt)
{
    internal Guid Actor { get; } = actor;
    internal Guid Authority { get; } = authority;
    internal Uri Origin { get; } = origin;
    internal string Bearer { get; } = bearer;
    internal DateTimeOffset ExpiresAt { get; } = expiresAt;
}

internal sealed class RemoteBenchCapture(Uri origin, Guid actor, BenchDefinition definition, string witness, DateTimeOffset expiresAt)
{
    internal Uri Origin { get; } = origin;
    internal Guid Actor { get; } = actor;
    internal BenchDefinition Definition { get; } = definition;
    internal string Witness { get; } = witness;
    internal DateTimeOffset ExpiresAt { get; } = expiresAt;
}
internal enum BenchIssuerConfirmation { ExactIssuerSnapshot = 1 }

/// <summary>Obtains evidence about the definition issuer, never about consumer routing, provider access or membership.</summary>
internal sealed class RemoteBenchIssuer : IDisposable
{
    private readonly Uri origin;
    private readonly Guid authority;
    private readonly HttpClient client;
    private readonly X509Certificate2? trustCertificate;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(10);

    internal RemoteBenchIssuer(Uri origin, Guid authority, X509Certificate2? trustRoot = null)
    {
        if (!IsHttpsOrigin(origin) || authority == Guid.Empty)
            throw new ArgumentException("Configure an HTTPS issuer origin and a nonempty authority UUID.");
        this.origin = origin;
        this.authority = authority;
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        if (trustRoot is not null)
        {
            trustCertificate = X509CertificateLoader.LoadCertificate(trustRoot.RawData);
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { trustCertificate }
                }
            };
        }
        client = new(handler) { MaxResponseContentBufferSize = 1024 * 1024 };
    }

    internal Task<Result<RemoteBenchCapture>> CaptureAsync(BenchIssuerRequestCredential credential, BenchKey key,
        CancellationToken ct) =>
        SendAsync(credential, key, HttpMethod.Get, null, credential.ExpiresAt, HttpStatusCode.OK, async (response, token) =>
        {
            if (!TryHeader(response, BenchDefinitionHost.WitnessHeader, out var witness) || !IsHex(witness, 64)
                || response.Content.Headers.ContentType?.MediaType != "application/json")
                return InvalidEvidence<RemoteBenchCapture>();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var value = await JsonSerializer.DeserializeAsync(stream, BenchDefinitionHost.Json.BenchDefinitionDocument, token);
            if (value is null || value.Authority != key.Authority || value.Id != key.Id
                || value.Owner == Guid.Empty || !IsHex(value.Revision, 32))
                return InvalidEvidence<RemoteBenchCapture>();
            var definition = new BenchDefinition(value.Authority, value.Id, value.Owner, value.Revision,
                BenchContent.Parse(value.Name, value.Rules));
            return Result<RemoteBenchCapture>.Ok(new(origin, credential.Actor, definition, witness, credential.ExpiresAt));
        }, ct);

    internal Task<Result<BenchIssuerConfirmation>> ConfirmAsync(BenchIssuerRequestCredential credential, RemoteBenchCapture capture,
        CancellationToken ct)
    {
        if (capture.Origin != origin || capture.Actor != credential.Actor)
            return Task.FromResult(Result<BenchIssuerConfirmation>.Fail(ErrorCode.PolicyViolation,
                "The definition capture belongs to a different issuer origin or requesting actor."));
        if (!IsHex(capture.Witness, 64))
            return Task.FromResult(InvalidEvidence<BenchIssuerConfirmation>());
        return SendAsync(credential, new(capture.Definition.Authority, capture.Definition.Id), HttpMethod.Post,
            capture.Witness, capture.ExpiresAt, HttpStatusCode.NoContent,
            (_, _) => Task.FromResult(Result<BenchIssuerConfirmation>.Ok(BenchIssuerConfirmation.ExactIssuerSnapshot)), ct);
    }

    private async Task<Result<T>> SendAsync<T>(BenchIssuerRequestCredential credential, BenchKey key, HttpMethod method,
        string? witness, DateTimeOffset captureExpiresAt, HttpStatusCode expectedStatus,
        Func<HttpResponseMessage, CancellationToken, Task<Result<T>>> accept, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (key.Authority != authority || key.Id == Guid.Empty)
            return Result<T>.Fail(ErrorCode.InvalidInput, "The requested Bench is not bound to this configured issuer.");
        if (credential.Authority != authority || !IsHttpsOrigin(credential.Origin) || credential.Origin != origin)
            return Result<T>.Fail(ErrorCode.PolicyViolation, "The credential is not authorized for this issuer audience.");
        var expiresAt = credential.ExpiresAt < captureExpiresAt ? credential.ExpiresAt : captureExpiresAt;
        var timeLeft = expiresAt - DateTimeOffset.UtcNow;
        if (credential.Actor == Guid.Empty || !IsHex(credential.Bearer, 64) || timeLeft <= TimeSpan.Zero)
            return ExpiredOrInvalid<T>();

        var path = $"{BenchDefinitionHost.Collection}/{authority:D}/{key.Id:D}" + (witness is null ? "" : "/release-check");
        var destination = new Uri(origin, path);
        using var request = new HttpRequestMessage(method, destination);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Bearer);
        if (witness is not null) request.Headers.Add(BenchDefinitionHost.WitnessHeader, witness);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeLeft < RequestBudget ? timeLeft : RequestBudget);
        try
        {
            using var response = await client.SendAsync(request, budget.Token);
            if (DateTimeOffset.UtcNow >= expiresAt) return ExpiredOrInvalid<T>();
            if (response.RequestMessage?.RequestUri != destination) return InvalidEvidence<T>();
            if (response.StatusCode != expectedStatus)
                return response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                        Result<T>.Fail(ErrorCode.PolicyViolation, "The issuer did not authorize this actor."),
                    HttpStatusCode.NotFound => Result<T>.Fail(ErrorCode.NotFound, "No accessible Bench matches the key."),
                    HttpStatusCode.Conflict => Result<T>.Fail(ErrorCode.Conflict, "The captured definition could not be confirmed."),
                    HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError =>
                        Result<T>.Fail(ErrorCode.Unavailable, "The definition issuer is unavailable."),
                    _ => InvalidEvidence<T>()
                };
            if (!TryHeader(response, BenchDefinitionHost.ActorHeader, out var actor))
                return InvalidEvidence<T>();
            if (!Guid.TryParseExact(actor, "D", out var authenticated) || authenticated == Guid.Empty || actor != authenticated.ToString("D"))
                return InvalidEvidence<T>();
            if (authenticated != credential.Actor)
                return Result<T>.Fail(ErrorCode.PolicyViolation, "The issuer authenticated a different requesting actor.");
            var accepted = await accept(response, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            return DateTimeOffset.UtcNow >= expiresAt ? ExpiredOrInvalid<T>() : accepted;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return DateTimeOffset.UtcNow >= expiresAt ? ExpiredOrInvalid<T>()
                : Result<T>.Fail(ErrorCode.Unavailable, "The definition issuer exceeded its request budget.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            return Result<T>.Fail(ErrorCode.Unavailable, "The definition issuer could not be reached securely.");
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            return InvalidEvidence<T>();
        }
    }

    private static bool TryHeader(HttpResponseMessage response, string name, out string value)
    {
        if (response.Headers.TryGetValues(name, out var values) && values.Take(2).ToArray() is [var only])
        {
            value = only;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool IsHex(string? value, int length) =>
        value is not null && value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsHttpsOrigin(Uri? value) => value is { IsAbsoluteUri: true }
        && value.Scheme == Uri.UriSchemeHttps && value.Host.Length != 0
        && value.UserInfo.Length == 0 && value.AbsolutePath == "/" && value.Query.Length == 0 && value.Fragment.Length == 0;

    private static Result<T> InvalidEvidence<T>() =>
        Result<T>.Fail(ErrorCode.Partial, "The definition issuer did not return valid evidence for this request.");

    private static Result<T> ExpiredOrInvalid<T>() =>
        Result<T>.Fail(ErrorCode.PolicyViolation, "The issuer request authorization is invalid or expired.");

    public void Dispose()
    {
        client.Dispose();
        trustCertificate?.Dispose();
    }
}
