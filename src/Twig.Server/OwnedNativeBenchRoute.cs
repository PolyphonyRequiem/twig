using Twig.Core;
using Twig.Providers.Native;

namespace Twig.Server.Definitions;

internal enum OwnedNativeIssuerEvidence { StableNativeHandle = 1 }

/// <summary>One immutable owner-admitted route with terminal revocation. This is not a membership resolver.</summary>
internal sealed class OwnedNativeBenchRoute : IDisposable
{
    private readonly Guid actor;
    private readonly NativeAuthority authority;
    private readonly NativeAuthority.BenchFileIdentity fileIdentity;
    private readonly FileStream admittedFile;
    private readonly CancellationToken stopping;
    private int revoked;

    private OwnedNativeBenchRoute(Guid actor, NativeAuthority authority, NativeAuthority.BenchFileIdentity fileIdentity, FileStream admittedFile,
        CancellationToken stopping) =>
        (this.actor, this.authority, this.fileIdentity, this.admittedFile, this.stopping) =
        (actor, authority, fileIdentity, admittedFile, stopping);

    internal static async Task<Result<OwnedNativeBenchRoute>> AdmitAsync(Guid actor, string path, Connection expected,
        CancellationToken stopping, CancellationToken ct = default)
    {
        if (actor == Guid.Empty || expected.Provider.Value != "twig" || expected.IdentityRef != NativeAuthority.CurrentPrincipal)
            return Result<OwnedNativeBenchRoute>.Fail(ErrorCode.PolicyViolation, "The requested route is not an owned native authority.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, ct);
        try
        {
            var opened = await NativeAuthority.OpenAsync(path, linked.Token);
            if (!opened.IsSuccess) return Result<OwnedNativeBenchRoute>.Fail(opened.Error);
            if (opened.Value.Connection != expected)
                return Result<OwnedNativeBenchRoute>.Fail(ErrorCode.Conflict, "The configured native route has changed.");
            var witness = await opened.Value.OpenBenchReadWitnessAsync(linked.Token);
            if (!witness.IsSuccess) return Result<OwnedNativeBenchRoute>.Fail(witness.Error);
            using var admission = witness.Value;
            linked.Token.ThrowIfCancellationRequested();
            return Result<OwnedNativeBenchRoute>.Ok(new(actor, opened.Value, admission.Identity, admission.DetachNamedFile(), stopping));
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Refused<OwnedNativeBenchRoute>();
        }
    }

    internal async Task<Result<OwnedNativeIssuerEvidence>> CheckIssuerSnapshotAsync(RemoteBenchIssuer issuer,
        BenchIssuerRequestCredential credential, RemoteBenchCapture capture, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Active || actor != credential.Actor || actor != capture.Actor)
            return Refused<OwnedNativeIssuerEvidence>();
        if (capture.Definition.Content.Rules.IsEmpty
            || capture.Definition.Content.Rules.Any(rule => rule.Resource.Provider != "twig"
                || rule.Resource.Scope != authority.Connection.ResourceScope || rule.Selector is not (BenchSelector.All or BenchSelector.Pin)))
            return Result<OwnedNativeIssuerEvidence>.Fail(ErrorCode.Unsupported, "The capture is outside the single admitted native route.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, ct);
        try
        {
            var opened = await authority.OpenBenchReadWitnessAsync(linked.Token);
            if (!opened.IsSuccess) return Result<OwnedNativeIssuerEvidence>.Fail(opened.Error);
            using var witness = opened.Value;
            if (!Active) return Refused<OwnedNativeIssuerEvidence>();
            if (witness.Identity != fileIdentity)
                return Result<OwnedNativeIssuerEvidence>.Fail(ErrorCode.Conflict, "The configured native authority file was replaced.");
            var confirmation = await issuer.ConfirmAsync(credential, capture, linked.Token);
            if (!confirmation.IsSuccess) return Result<OwnedNativeIssuerEvidence>.Fail(confirmation.Error);
            if (confirmation.Value != BenchIssuerConfirmation.ExactIssuerSnapshot)
                return Result<OwnedNativeIssuerEvidence>.Fail(ErrorCode.Partial, "The issuer did not confirm the exact capture.");
            var current = await witness.CheckAsync(linked.Token);
            ct.ThrowIfCancellationRequested();
            if (!Active) return Refused<OwnedNativeIssuerEvidence>();
            return current.IsSuccess ? Result<OwnedNativeIssuerEvidence>.Ok(OwnedNativeIssuerEvidence.StableNativeHandle)
                : Result<OwnedNativeIssuerEvidence>.Fail(current.Error);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Refused<OwnedNativeIssuerEvidence>();
        }
    }

    private bool Active => Volatile.Read(ref revoked) == 0 && !stopping.IsCancellationRequested;

    private static Result<T> Refused<T>() => Result<T>.Fail(ErrorCode.PolicyViolation, "The owned native route is not admitted.");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref revoked, 1) == 0)
            admittedFile.Dispose();
    }
}
