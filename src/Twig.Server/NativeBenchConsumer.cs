using System.Collections.Immutable;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Twig.Core;

namespace Twig.Server.Definitions;

internal sealed record NativeBenchConsumerOptions(Guid IssuerActor, Guid IssuerAuthority, Uri IssuerOrigin,
    string NativeDatabasePath, Connection NativeConnection, X509Certificate2? IssuerTrustRoot = null);

/// <summary>Host-owned composition for one Windows owner and one remote issuer actor; exposes no transport.</summary>
internal sealed class NativeBenchConsumer : IDisposable
{
    private readonly string owner;
    private readonly Guid issuerActor;
    private readonly RemoteBenchIssuer issuer;
    private readonly OwnedNativeBenchRoute route;
    private readonly CancellationToken stopping;
    private int disposed;
    internal string ResourceScope { get; }

    private NativeBenchConsumer(string owner, Guid issuerActor, RemoteBenchIssuer issuer,
        OwnedNativeBenchRoute route, CancellationToken stopping, string resourceScope) =>
        (this.owner, this.issuerActor, this.issuer, this.route, this.stopping, ResourceScope) =
        (owner, issuerActor, issuer, route, stopping, resourceScope);

    internal static async Task<Result<NativeBenchConsumer>> StartAsync(NativeBenchConsumerOptions options,
        IHostApplicationLifetime lifetime, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Result<NativeBenchConsumer>.Fail(ErrorCode.Unsupported, "The native consumer requires the Windows owner.");
        var owner = BenchHost.WindowsOwner();
        if (options.NativeConnection.IdentityRef != owner)
            return Result<NativeBenchConsumer>.Fail(ErrorCode.PolicyViolation, "The configured native route is not owned by this host.");
        RemoteBenchIssuer issuer;
        try { issuer = new(options.IssuerOrigin, options.IssuerAuthority, options.IssuerTrustRoot); }
        catch (ArgumentException)
        {
            return Result<NativeBenchConsumer>.Fail(ErrorCode.InvalidInput, "Configure an exact trusted definition issuer.");
        }

        var transferred = false;
        try
        {
            var admitted = await OwnedNativeBenchRoute.AdmitAsync(options.IssuerActor, options.NativeDatabasePath,
                options.NativeConnection, lifetime.ApplicationStopping, ct);
            if (!admitted.IsSuccess) return Result<NativeBenchConsumer>.Fail(admitted.Error);
            transferred = true;
            return Result<NativeBenchConsumer>.Ok(new(owner, options.IssuerActor, issuer, admitted.Value,
                lifetime.ApplicationStopping, options.NativeConnection.ResourceScope));
        }
        finally
        {
            if (!transferred) issuer.Dispose();
        }
    }

    internal async Task<Result<OwnedNativeMembershipCapture>> CaptureAsync(ClaimsPrincipal authenticatedRequester,
        BenchIssuerRequestCredential requestCredential, BenchKey key, ImmutableArray<BenchRule> workspaceExclusions,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Active || authenticatedRequester.Identity is not { IsAuthenticated: true }
            || !BenchHost.IsWindowsOwner(authenticatedRequester, owner) || requestCredential.Actor != issuerActor)
            return Denied();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        try
        {
            var capture = await issuer.CaptureAsync(requestCredential, key, request.Token);
            if (!Active) return Denied();
            if (!capture.IsSuccess) return Result<OwnedNativeMembershipCapture>.Fail(capture.Error);
            var result = await route.CaptureMembershipAsync(issuer, requestCredential, capture.Value, workspaceExclusions, request.Token);
            return Active ? result : Denied();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !Active)
        {
            return Denied();
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0)
        {
            return Denied();
        }
    }

    internal async Task<BenchMembership> ResolveAsync(ClaimsPrincipal authenticatedRequester,
        BenchIssuerRequestCredential requestCredential, BenchKey key, CancellationToken ct)
    {
        var result = await CaptureAsync(authenticatedRequester, requestCredential, key, [], ct);
        ct.ThrowIfCancellationRequested();
        if (!MayPublish(requestCredential.ExpiresAt)) return new BenchMembership.Refused(BenchFailure.Denied);
        return result.IsSuccess
            ? new BenchMembership.Current(result.Value.DefinitionRevision, result.Value.CandidateKeys)
            : new BenchMembership.Refused(BenchResolver.Failure(result.Error));
    }

    internal bool MayPublish(DateTimeOffset expiresAt) => Active && DateTimeOffset.UtcNow < expiresAt;
    internal CancellationToken Stopping => stopping;
    private bool Active => Volatile.Read(ref disposed) == 0 && !stopping.IsCancellationRequested && route.Active;
    private static Result<OwnedNativeMembershipCapture> Denied() =>
        Result<OwnedNativeMembershipCapture>.Fail(ErrorCode.PolicyViolation, "The requester is not admitted on this native consumer.");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        route.Dispose();
        issuer.Dispose();
    }
}
