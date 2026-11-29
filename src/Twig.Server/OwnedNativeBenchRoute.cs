using System.Collections.Immutable;
using Twig.Core;
using Twig.Providers.Native;

namespace Twig.Server.Definitions;

internal enum OwnedNativeIssuerEvidence { StableNativeHandle = 1 }
internal sealed record OwnedNativeMembershipCapture(string DefinitionRevision, ImmutableArray<ItemKey> CandidateKeys);

/// <summary>One immutable owner-admitted route with terminal revocation. This is not a membership resolver.</summary>
internal sealed class OwnedNativeBenchRoute : IDisposable
{
    private readonly Guid actor;
    private readonly NativeAuthority authority;
    private readonly NativeAuthority.BenchFileIdentity fileIdentity;
    private readonly FileStream admittedFile;
    private readonly CancellationToken stopping;
    private readonly string routeIncarnation = Guid.NewGuid().ToString("N");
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

    internal Task<Result<OwnedNativeIssuerEvidence>> CheckIssuerSnapshotAsync(RemoteBenchIssuer issuer,
        BenchIssuerRequestCredential credential, RemoteBenchCapture capture, CancellationToken ct) =>
        WithIssuerWitnessAsync(issuer, credential, capture,
            (_, _) => Task.FromResult(Result<OwnedNativeIssuerEvidence>.Ok(OwnedNativeIssuerEvidence.StableNativeHandle)), ct);

    internal Task<Result<OwnedNativeMembershipCapture>> CaptureMembershipAsync(RemoteBenchIssuer issuer,
        BenchIssuerRequestCredential credential, RemoteBenchCapture capture, ImmutableArray<BenchRule> workspaceExclusions,
        CancellationToken ct)
    {
        if (workspaceExclusions.IsDefault || workspaceExclusions.Length > 256
            || workspaceExclusions.Any(rule => rule is null || rule.Effect != BenchRuleEffect.Exclude))
            return Task.FromResult(Result<OwnedNativeMembershipCapture>.Fail(ErrorCode.InvalidInput, "Supply bounded workspace exclusions."));
        return WithIssuerWitnessAsync(issuer, credential, capture, async (witness, token) =>
        {
            var rules = BenchResolver.RulesWithWorkspaceExclusions(capture.Definition, workspaceExclusions).ToArray();
            if (rules.Any(rule => rule.Selector is not (BenchSelector.All or BenchSelector.Pin)))
                return Result<OwnedNativeMembershipCapture>.Fail(ErrorCode.Unsupported, "The capture contains an unsupported native selector.");
            var items = await witness.CaptureItemsAsync(BenchResolver.MaxObservedKeys, token);
            if (!items.IsSuccess) return Result<OwnedNativeMembershipCapture>.Fail(items.Error);
            var connection = authority.Connection;
            var resource = new BenchResource(connection.Provider.Value, connection.ResourceScope);
            var route = new SelectedBenchRoute(new(connection, routeIncarnation), BenchRoutingMode.ExplicitBinding);
            var evaluated = await BenchResolver.CaptureRulesAsync(rules,
                new Dictionary<BenchResource, SelectedBenchRoute> { [resource] = route }, ReadPage, token);
            return evaluated.IsSuccess
                ? Result<OwnedNativeMembershipCapture>.Ok(new(capture.Definition.Revision, evaluated.Value.Members))
                : Result<OwnedNativeMembershipCapture>.Fail(evaluated.Error);

            Task<Result<QueryPage>> ReadPage(SelectedBenchRoute selected, BenchSelector selector, string? cursor,
                CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested();
                if (selected != route || cursor is not null)
                    return Task.FromResult(Result<QueryPage>.Fail(ErrorCode.Partial, "The native snapshot cannot resume or change routes."));
                var page = selector switch
                {
                    BenchSelector.All => items.Value,
                    BenchSelector.Pin => [.. items.Value.Where(item => item.Key == BenchResolver.PinKey(route.Route, selector))],
                    _ => throw new InvalidOperationException("An unsupported native selector passed validation.")
                };
                return Task.FromResult(Result<QueryPage>.Ok(new(page, [], null, true)));
            }
        }, ct);
    }

    private async Task<Result<T>> WithIssuerWitnessAsync<T>(RemoteBenchIssuer issuer,
        BenchIssuerRequestCredential credential, RemoteBenchCapture capture,
        Func<NativeAuthority.BenchReadWitness, CancellationToken, Task<Result<T>>> prepare, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Active || actor != credential.Actor || actor != capture.Actor)
            return Refused<T>();
        if (capture.Definition.Content.Rules.IsEmpty
            || capture.Definition.Content.Rules.Any(rule => rule.Resource.Provider != "twig"
                || rule.Resource.Scope != authority.Connection.ResourceScope || rule.Selector is not (BenchSelector.All or BenchSelector.Pin)))
            return Result<T>.Fail(ErrorCode.Unsupported, "The capture is outside the single admitted native route.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, ct);
        try
        {
            var opened = await authority.OpenBenchReadWitnessAsync(linked.Token);
            if (!opened.IsSuccess) return Result<T>.Fail(opened.Error);
            using var witness = opened.Value;
            if (!Active) return Refused<T>();
            if (witness.Identity != fileIdentity)
                return Result<T>.Fail(ErrorCode.Conflict, "The configured native authority file was replaced.");
            var prepared = await prepare(witness, linked.Token);
            if (!prepared.IsSuccess) return prepared;
            if (!Active) return Refused<T>();
            var confirmation = await issuer.ConfirmAsync(credential, capture, linked.Token);
            if (!confirmation.IsSuccess) return Result<T>.Fail(confirmation.Error);
            if (confirmation.Value != BenchIssuerConfirmation.ExactIssuerSnapshot)
                return Result<T>.Fail(ErrorCode.Partial, "The issuer did not confirm the exact capture.");
            var current = await witness.CheckAsync(linked.Token);
            ct.ThrowIfCancellationRequested();
            if (!Active) return Refused<T>();
            return current.IsSuccess ? prepared : Result<T>.Fail(current.Error);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Refused<T>();
        }
    }

    internal bool Active => Volatile.Read(ref revoked) == 0 && !stopping.IsCancellationRequested;

    private static Result<T> Refused<T>() => Result<T>.Fail(ErrorCode.PolicyViolation, "The owned native route is not admitted.");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref revoked, 1) == 0)
            admittedFile.Dispose();
    }
}
