using System.Text.Json;
using Twig.Core;
using Twig.Infrastructure.Persistence;
using Twig.Infrastructure.Auth;
using Twig.Infrastructure.Persistence.ProviderTargets;

using Twig.Infrastructure.Config;
using Twig.Infrastructure.Serialization;

namespace Twig.Infrastructure.Persistence;

/// <summary>
/// Worktree-local implementation of <see cref="IPrimaryScopeAttachmentStore"/>.
/// AB#736 §9.3 seam that AB#738 owns and AB#739 extends with a
/// cross-process CAS handshake through an OS-visible file lock plus a
/// monotonic revision counter.
/// <para>
/// Every mutating operation runs the sequence: acquire the exclusive
/// <c>attachment.json.lock</c> file via <see cref="FileStream"/> with
/// <see cref="FileShare.None"/>, read the current document (validating
/// the layout / worktree / connectionRef ordering §6.4), compare the
/// caller's expected revision against the on-disk revision, run the
/// mutation, bump revision + write via temp-file rename, then release
/// the lock. Because <see cref="FileShare.None"/> yields an
/// <see cref="IOException"/> on any peer's open attempt, this
/// serializes writers across processes on the same worktree checkout —
/// the in-process semaphore alone was not sufficient.
/// </para>
/// </summary>
internal sealed class WorktreeLocalAttachmentStore : IDisposable
{
    private readonly TwigPaths _paths;
    private readonly TwigConfiguration _config;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly string? _initialBindingPin;

    internal const string LayoutFileName = "layout.json";
    internal const string WorktreeFileName = "worktree.json";
    internal const string AttachmentFileName = "attachment.json";
    internal const string AttachmentLockFileName = "attachment.json.lock";
    internal const string TmpDirName = "tmp";

    private const int LockAcquireMaxAttempts = 400;
    private const int LockAcquireDelayMs = 25;

    public WorktreeLocalAttachmentStore(TwigPaths paths, TwigConfiguration config, TimeProvider clock, string? initialBindingPin = null)
    {
        _paths = paths;
        _config = config;
        _clock = clock;
        _initialBindingPin = initialBindingPin;
    }

    public bool IsManagedWorktree()
    {
        if (string.IsNullOrEmpty(_paths.TwigDir))
            return false;
        if (Directory.Exists(_paths.TwigDir))
            return true;
        return !string.IsNullOrEmpty(_paths.RepoConfigPath) && File.Exists(_paths.RepoConfigPath);
    }

    public async Task<Result<PrimaryScopeAttachment>> ReadAsync(CancellationToken ct = default)
    {
        var res = await ReadInternalAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccess)
            return NativeResults.Fail<PrimaryScopeAttachment>(res.Error);
        return NativeResults.Ok(res.Value.Projection);
    }

    public async Task<Result<VersionedPrimaryScopeAttachment>> ReadWithRevisionAsync(CancellationToken ct = default)
    {
        var res = await ReadInternalAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccess)
            return NativeResults.Fail<VersionedPrimaryScopeAttachment>(res.Error);
        return NativeResults.Ok(new VersionedPrimaryScopeAttachment(res.Value.Projection, res.Value.Document.Revision));
    }

    internal async Task<Result<(VersionedPrimaryScopeAttachment Attachment, WorktreeAnchor Anchor)>> ReadForBindingAsync(CancellationToken ct)
    {
        var res = await ReadInternalAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccess)
            return NativeResults.Fail<(VersionedPrimaryScopeAttachment, WorktreeAnchor)>(res.Error);
        return NativeResults.Ok((new VersionedPrimaryScopeAttachment(res.Value.Projection, res.Value.Document.Revision), res.Value.Anchor));
    }

    public Task<Result<bool>> WriteAsync(PrimaryScopeAttachment attachment, long expectedRevision = -1, CancellationToken ct = default)
        => MutateAsync(
            expectedRevision: expectedRevision,
            build: current => attachment with { BindingPin = current.BindingPin },
            scopeCheck: null,
            requireScopeKind: null,
            ct: ct);
    public async Task<Result<bool>> InitializeAsync(CancellationToken ct = default)
    {
        if (!WorktreeAnchorDetector.TryDetect(_paths.StartDir ?? _paths.TwigDir, out var anchor, out var anchorFailure))
            return NativeResults.Fail(anchorFailure);
        if (LegacyLayoutDetector.IsLegacyLayoutPresent(_paths.TwigDir))
            return NativeResults.Fail(AttachmentStorageFailure.LegacyLayoutPresent);

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var attachmentPath = Path.Combine(_paths.TwigDir, AttachmentFileName);
            if (_initialBindingPin is not null && File.Exists(attachmentPath))
                return NativeResults.Fail("binding-initialization-requires-fresh-checkout: use guarded 'twig connection pin' for an existing attachment.");
            Directory.CreateDirectory(_paths.TwigDir);
            await EnsureLayoutMarkerAsync(ct).ConfigureAwait(false);
            await WriteFingerprintAsync(anchor, ct).ConfigureAwait(false);

            if (!File.Exists(attachmentPath))
            {
                var empty = AttachmentDocument.Empty(ConnectionRefResolver.Compute(_config)) with { BindingPin = _initialBindingPin };
                await WriteJsonAtomicAsync(attachmentPath, empty, TwigJsonContext.Default.AttachmentDocument, ct)
                    .ConfigureAwait(false);
            }
            return NativeResults.Ok();
        }
        catch (OperationCanceledException) { throw; }
        catch (IOException ex) { return NativeResults.Fail($"{AttachmentStorageFailure.AtomicWriteFailed}: {ex.Message}"); }
        catch (UnauthorizedAccessException ex) { return NativeResults.Fail($"{AttachmentStorageFailure.AtomicWriteFailed}: {ex.Message}"); }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task<Result<bool>> LinkClaimAsync(
        string claimId,
        DateTimeOffset mintedAt,
        string expectedPrimaryScopeKind,
        int expectedWorkItemId,
        long expectedRevision,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(claimId))
            return Task.FromResult(NativeResults.Fail($"{AttachmentStorageFailure.AtomicWriteFailed}: claimId is required."));
        if (string.IsNullOrEmpty(expectedPrimaryScopeKind))
            return Task.FromResult(NativeResults.Fail($"{AttachmentStorageFailure.AtomicWriteFailed}: expectedPrimaryScopeKind is required."));
        if (expectedWorkItemId <= 0)
            return Task.FromResult(NativeResults.Fail($"{AttachmentStorageFailure.AtomicWriteFailed}: expectedWorkItemId must be positive."));

        return MutateAsync(
            expectedRevision: expectedRevision,
            build: current => current with { ActiveClaim = new ActiveClaimReference(claimId, mintedAt) },
            scopeCheck: current =>
            {
                if (current.PrimaryScope is not { } scope) return AttachmentStorageFailure.AttachmentScopeMismatch;
                if (scope.WorkItemId != expectedWorkItemId) return AttachmentStorageFailure.AttachmentScopeMismatch;
                return null;
            },
            requireScopeKind: expectedPrimaryScopeKind,
            ct: ct);
    }

    public Task<Result<bool>> UnlinkClaimAsync(string expectedClaimId, long expectedRevision, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(expectedClaimId))
            return Task.FromResult(NativeResults.Fail($"{AttachmentStorageFailure.AtomicWriteFailed}: expectedClaimId is required."));

        return MutateAsync(
            expectedRevision: expectedRevision,
            build: current =>
            {
                if (current.ActiveClaim is null
                    || !string.Equals(current.ActiveClaim.Value.ClaimId, expectedClaimId, StringComparison.Ordinal))
                {
                    return current; // idempotent short-circuit
                }
                return current with { ActiveClaim = null };
            },
            scopeCheck: null,
            requireScopeKind: null,
            ct: ct);
    }

    // ── Internals ────────────────────────────────────────────────────

    private readonly record struct ReadOutcome(PrimaryScopeAttachment Projection, AttachmentDocument Document, WorktreeAnchor Anchor);

    private async Task<Result<ReadOutcome>> ReadInternalAsync(CancellationToken ct)
    {
        using var operation = Auth.ConnectionOperationGate.Acquire(Path.GetDirectoryName(_paths.TwigDir)!);
        ct.ThrowIfCancellationRequested();
        if (!WorktreeAnchorDetector.TryDetect(_paths.StartDir ?? _paths.TwigDir, out var anchor, out var anchorFailure))
            return NativeResults.Fail<ReadOutcome>(anchorFailure);
        if (LegacyLayoutDetector.IsLegacyLayoutPresent(_paths.TwigDir))
            return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.LegacyLayoutPresent);

        var layoutPath = Path.Combine(_paths.TwigDir, LayoutFileName);
        if (!File.Exists(layoutPath))
            return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.LayoutMarkerMissing);

        var layoutValidation = await ValidateLayoutMarkerAsync(layoutPath, ct).ConfigureAwait(false);
        if (layoutValidation is not null)
            return NativeResults.Fail<ReadOutcome>(layoutValidation);

        var driftError = await ValidateFingerprintAsync(anchor, ct).ConfigureAwait(false);
        if (driftError is not null)
            return NativeResults.Fail<ReadOutcome>(driftError);

        var connectionRef = ConnectionRefResolver.Compute(_config);
        var attachmentPath = Path.Combine(_paths.TwigDir, AttachmentFileName);
        if (!File.Exists(attachmentPath))
            return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.LayoutMarkerMissing);

        AttachmentDocument? doc;
        try
        {
            await using var stream = File.OpenRead(attachmentPath);
            doc = await JsonSerializer.DeserializeAsync(
                stream, TwigJsonContext.Default.AttachmentDocument, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (JsonException) { return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid); }
        catch (IOException ex) { return NativeResults.Fail<ReadOutcome>($"{AttachmentStorageFailure.AtomicWriteFailed}: {ex.Message}"); }

        if (doc is null) return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
        if (!string.Equals(doc.Schema, AttachmentDocument.CurrentSchema, StringComparison.Ordinal)
            || doc.Version != AttachmentDocument.CurrentVersion)
        {
            // AB#736 §Versioned persistence: an incompatible/newer document is
            // fail-closed. Silently accepting it and rewriting it as v1 would
            // drop fields this binary doesn't know about — a corruption path.
            return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
        }
        if (doc.Revision < 0) return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
        if (doc.BindingPin is not null && string.IsNullOrWhiteSpace(doc.BindingPin))
            return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
        if (string.IsNullOrEmpty(doc.ConnectionRef)) return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
        if (!string.Equals(doc.ConnectionRef, connectionRef, StringComparison.Ordinal))
            return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.AttachmentConnectionMismatch);

        PrimaryScope? scope = null;
        if (doc.PrimaryScope is { } ps)
        {
            if (ps.WorkItemId <= 0) return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
            if (string.IsNullOrEmpty(ps.Kind)) return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
            if (!DateTimeOffset.TryParse(ps.AttachedAt, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var attachedAt))
                return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
            if (string.IsNullOrEmpty(ps.WorkItemUrl))
                return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
            if (!AdoWorkItemUrlValidator.OriginMatches(ps.WorkItemUrl, _config.Organization, _config.Project))
                return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.AttachmentConnectionMismatch);
            scope = new PrimaryScope(ps.WorkItemId, ps.WorkItemUrl, attachedAt);
        }

        ActiveClaimReference? claim = null;
        if (doc.ActiveClaim is { } ac)
        {
            if (string.IsNullOrEmpty(ac.ClaimId)) return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
            if (!DateTimeOffset.TryParse(ac.MintedAt, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var mintedAt))
                return NativeResults.Fail<ReadOutcome>(AttachmentStorageFailure.CheckedInConfigInvalid);
            claim = new ActiveClaimReference(ac.ClaimId, mintedAt);
        }

        return NativeResults.Ok(new ReadOutcome(new PrimaryScopeAttachment(doc.ConnectionRef, scope, claim, doc.BindingPin), doc, anchor));
    }

    private async Task<Result<bool>> MutateAsync(
        long expectedRevision,
        Func<PrimaryScopeAttachment, PrimaryScopeAttachment> build,
        Func<PrimaryScopeAttachment, string?>? scopeCheck,
        string? requireScopeKind,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var operation = Auth.ConnectionOperationGate.Acquire(Path.GetDirectoryName(_paths.TwigDir)!, exclusive: true);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        FileStream? lockHandle = null;
        try
        {
            lockHandle = await AcquireCrossProcessLockAsync(ct).ConfigureAwait(false);
            if (lockHandle is null)
                return NativeResults.Fail(AttachmentStorageFailure.AttachmentVersionMismatch);

            var markerPath = Path.Combine(_paths.TwigDir, "cache", MirrorAdmission.MarkerFile);
            if (File.Exists(markerPath))
            {
                var admission = MirrorAdmission.ReadDocument(markerPath);
                MirrorAdmission.ValidateNoUnfinishedTransition(admission.RegistryPath, admission.Fingerprint);
            }

            var readRes = await ReadInternalAsync(ct).ConfigureAwait(false);
            if (!readRes.IsSuccess)
                return NativeResults.Fail(readRes.Error);

            var currentProjection = readRes.Value.Projection;
            var currentDoc = readRes.Value.Document;

            if (expectedRevision >= 0 && currentDoc.Revision != expectedRevision)
                return NativeResults.Fail(AttachmentStorageFailure.AttachmentVersionMismatch);

            if (scopeCheck is not null)
            {
                var scopeErr = scopeCheck(currentProjection);
                if (scopeErr is not null)
                    return NativeResults.Fail(scopeErr);
            }
            if (requireScopeKind is not null)
            {
                var storedKind = currentDoc.PrimaryScope?.Kind;
                if (!string.Equals(storedKind, requireScopeKind, StringComparison.Ordinal))
                    return NativeResults.Fail(AttachmentStorageFailure.AttachmentScopeMismatch);
            }

            var next = build(currentProjection);
            if (ReferenceEquals(next, currentProjection) || next.Equals(currentProjection))
                return NativeResults.Ok(); // no-op

            var expectedRef = ConnectionRefResolver.Compute(_config);
            if (!string.Equals(next.ConnectionRef, expectedRef, StringComparison.Ordinal))
                return NativeResults.Fail(AttachmentStorageFailure.AttachmentConnectionMismatch);

            var nextDoc = BuildDocument(next, currentDoc.Revision + 1);
            var attachmentPath = Path.Combine(_paths.TwigDir, AttachmentFileName);
            try
            {
                await WriteJsonAtomicAsync(attachmentPath, nextDoc, TwigJsonContext.Default.AttachmentDocument, ct)
                    .ConfigureAwait(false);
                return NativeResults.Ok();
            }
            catch (IOException ex) { return NativeResults.Fail($"{AttachmentStorageFailure.AtomicWriteFailed}: {ex.Message}"); }
            catch (UnauthorizedAccessException ex) { return NativeResults.Fail($"{AttachmentStorageFailure.AtomicWriteFailed}: {ex.Message}"); }
        }
        finally
        {
            lockHandle?.Dispose();
            _writeGate.Release();
        }
    }

    /// <summary>Acquires an exclusive OS-visible lock via
    /// <c>attachment.json.lock</c>. <see cref="FileShare.None"/> gives any
    /// peer process an <see cref="IOException"/> when it attempts to
    /// open, which is the cross-process serialization signal. Bounded
    /// retry so a stale lock does not permanently block us; a
    /// long-outstanding lock returns null → the caller surfaces as
    /// <c>attachment-version-mismatch</c>.</summary>
    private async Task<FileStream?> AcquireCrossProcessLockAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_paths.TwigDir);
        var lockPath = Path.Combine(_paths.TwigDir, AttachmentLockFileName);
        for (var attempt = 0; attempt < LockAcquireMaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    options: FileOptions.DeleteOnClose);
            }
            catch (IOException)
            {
                await Task.Delay(LockAcquireDelayMs, ct).ConfigureAwait(false);
            }
        }
        return null;
    }

    private static AttachmentDocument BuildDocument(PrimaryScopeAttachment attachment, long nextRevision) =>
        new(
            Schema: AttachmentDocument.CurrentSchema,
            Version: AttachmentDocument.CurrentVersion,
            Revision: nextRevision,
            ConnectionRef: attachment.ConnectionRef,
            PrimaryScope: attachment.PrimaryScope is { } scope
                ? new AttachmentPrimaryScope(
                    Kind: "ado-workitem",
                    WorkItemId: scope.WorkItemId,
                    WorkItemUrl: scope.WorkItemUrl,
                    AttachedAt: scope.AttachedAt.ToUniversalTime().ToString("o"))
                : null,
            ActiveClaim: attachment.ActiveClaim is { } claim
                ? new AttachmentActiveClaim(claim.ClaimId, claim.MintedAt.ToUniversalTime().ToString("o"))
                : null,
            BindingPin: attachment.BindingPin);

    private async Task EnsureLayoutMarkerAsync(CancellationToken ct)
    {
        var path = Path.Combine(_paths.TwigDir, LayoutFileName);
        if (File.Exists(path)) return;

        var doc = new LayoutMarkerDocument(
            Schema: LayoutMarkerDocument.CurrentSchema,
            Version: LayoutMarkerDocument.CurrentVersion,
            InitializedAt: _clock.GetUtcNow().ToString("o"),
            CreatedBy: "twig-cli/attachment");
        await WriteJsonAtomicAsync(path, doc, TwigJsonContext.Default.LayoutMarkerDocument, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates the on-disk <c>layout.json</c> marker's schema+version. A
    /// mismatch surfaces <c>layout-marker-missing</c> so a caller with an
    /// unrecognised or newer marker fails closed rather than adopting the
    /// layout under an incompatible schema.
    /// </summary>
    private async Task<string?> ValidateLayoutMarkerAsync(string layoutPath, CancellationToken ct)
    {
        LayoutMarkerDocument? doc;
        try
        {
            await using var stream = File.OpenRead(layoutPath);
            doc = await JsonSerializer.DeserializeAsync(
                stream, TwigJsonContext.Default.LayoutMarkerDocument, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { return AttachmentStorageFailure.LayoutMarkerMissing; }
        if (doc is null) return AttachmentStorageFailure.LayoutMarkerMissing;
        if (!string.Equals(doc.Schema, LayoutMarkerDocument.CurrentSchema, StringComparison.Ordinal)
            || doc.Version != LayoutMarkerDocument.CurrentVersion)
            return AttachmentStorageFailure.LayoutMarkerMissing;
        return null;
    }

    private async Task WriteFingerprintAsync(WorktreeAnchor anchor, CancellationToken ct)
    {
        var path = Path.Combine(_paths.TwigDir, WorktreeFileName);
        var doc = new WorktreeFingerprintDocument(
            Schema: WorktreeFingerprintDocument.CurrentSchema,
            Version: WorktreeFingerprintDocument.CurrentVersion,
            WorktreeFingerprint: new WorktreeFingerprintTuple(anchor.GitCommonDir, anchor.WorktreeGitDir, anchor.WorktreeRoot));
        await WriteJsonAtomicAsync(path, doc, TwigJsonContext.Default.WorktreeFingerprintDocument, ct)
            .ConfigureAwait(false);
    }

    private async Task<string?> ValidateFingerprintAsync(WorktreeAnchor live, CancellationToken ct)
    {
        var path = Path.Combine(_paths.TwigDir, WorktreeFileName);
        if (!File.Exists(path)) return AttachmentStorageFailure.WorktreeFingerprintDrift;

        WorktreeFingerprintDocument? doc;
        try
        {
            await using var stream = File.OpenRead(path);
            doc = await JsonSerializer.DeserializeAsync(
                stream, TwigJsonContext.Default.WorktreeFingerprintDocument, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { return AttachmentStorageFailure.WorktreeFingerprintDrift; }

        if (doc is null) return AttachmentStorageFailure.WorktreeFingerprintDrift;
        // AB#736 §Versioned persistence: an incompatible fingerprint marker
        // fails closed rather than silently accepting an unknown shape.
        if (!string.Equals(doc.Schema, WorktreeFingerprintDocument.CurrentSchema, StringComparison.Ordinal)
            || doc.Version != WorktreeFingerprintDocument.CurrentVersion)
        {
            return AttachmentStorageFailure.WorktreeFingerprintDrift;
        }

        var stored = doc.WorktreeFingerprint;
        if (string.IsNullOrEmpty(stored.WorktreeRoot)
            || string.IsNullOrEmpty(stored.GitCommonDir)
            || string.IsNullOrEmpty(stored.WorktreeGitDir))
            return AttachmentStorageFailure.WorktreeFingerprintDrift;

        if (!PathsEqual(stored.WorktreeRoot, live.WorktreeRoot)
            || !PathsEqual(stored.GitCommonDir, live.GitCommonDir)
            || !PathsEqual(stored.WorktreeGitDir, live.WorktreeGitDir))
        {
            return AttachmentStorageFailure.WorktreeFingerprintDrift;
        }
        return null;
    }

    private static bool PathsEqual(string a, string b)
    {
        if (string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b)) return true;
        var comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        return comparer.Equals(Path.GetFullPath(a), Path.GetFullPath(b));
    }

    private async Task WriteJsonAtomicAsync<T>(
        string targetPath,
        T value,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
    {
        var tmpDir = Path.Combine(_paths.TwigDir, TmpDirName);
        Directory.CreateDirectory(tmpDir);
        var tmpPath = Path.Combine(tmpDir, $"{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough | FileOptions.Asynchronous,
                BufferSize = 4096,
            };
            await using (var stream = new FileStream(tmpPath, options))
            {
                await JsonSerializer.SerializeAsync(stream, value, typeInfo, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* best-effort */ }
            throw;
        }
    }

    public void Dispose() => _writeGate.Dispose();
}

/// <summary>
/// Detects the legacy pre-AB#736 layout so runtime storage reads/writes
/// refuse fail-closed rather than adopt the old tree silently.
/// </summary>
internal static class LegacyLayoutDetector
{
    /// <summary>
    /// Returns <c>true</c> when either legacy predicate matches — a nested
    /// <c>{org}/{project}/twig.db</c> tree OR a flat pre-T1 <c>twig.db</c> at
    /// the workspace root. Design §7 requires both predicates to be checked
    /// independently EVEN when the current-shape <c>layout.json</c> marker
    /// exists; a mixed tree is a corruption signal, not a valid workspace.
    /// </summary>
    public static bool IsLegacyLayoutPresent(string? twigDir)
    {
        if (string.IsNullOrEmpty(twigDir) || !Directory.Exists(twigDir))
            return false;
        return HasNestedLegacyDb(twigDir) || HasFlatLegacyDb(twigDir);
    }

    /// <summary>Design §7 predicate #1: any <c>.twig/{org}/{project}/twig.db</c>.</summary>
    public static bool HasNestedLegacyDb(string twigDir)
    {
        try
        {
            foreach (var orgDir in Directory.EnumerateDirectories(twigDir))
            {
                var name = Path.GetFileName(orgDir);
                if (string.Equals(name, WorktreeLocalAttachmentStore.TmpDirName, StringComparison.Ordinal)
                    || string.Equals(name, "cache", StringComparison.Ordinal)
                    || name.StartsWith('.'))
                    continue;
                foreach (var projectDir in Directory.EnumerateDirectories(orgDir))
                {
                    if (File.Exists(Path.Combine(projectDir, "twig.db")))
                        return true;
                }
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        return false;
    }

    /// <summary>Design §7 predicate #2: a flat pre-T1 <c>twig.db</c> at the workspace root.</summary>
    public static bool HasFlatLegacyDb(string twigDir)
    {
        try { return File.Exists(Path.Combine(twigDir, "twig.db")); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Atomically archives <c>.twig/</c> to
    /// <c>.twig-legacy-&lt;timestamp&gt;/</c> as a whole-tree rename. No
    /// conversion, no per-file migration — the point is a supported recovery
    /// path for a legacy-detected checkout, not silent adoption. A rename
    /// failure leaves the source intact and returns
    /// <see cref="AttachmentStorageFailure.LegacyLayoutArchiveFailed"/>.
    /// </summary>
    public static Twig.Core.Result<string> ArchiveLegacyLayout(string twigDir, TimeProvider clock)
    {
        if (string.IsNullOrEmpty(twigDir) || !Directory.Exists(twigDir))
            return NativeResults.Ok(string.Empty);
        var parent = Path.GetDirectoryName(twigDir);
        if (string.IsNullOrEmpty(parent))
            return NativeResults.Fail<string>(AttachmentStorageFailure.LegacyLayoutArchiveFailed);
        var stamp = clock.GetUtcNow().UtcDateTime.ToString("yyyyMMddTHHmmssZ", System.Globalization.CultureInfo.InvariantCulture);
        var target = Path.Combine(parent, $".twig-legacy-{stamp}");
        // Uniqueness under fast-repeat: append a short suffix if the target
        // exists. Same-second archives get a monotonic disambiguator rather
        // than colliding.
        var attempt = 0;
        while (Directory.Exists(target) || File.Exists(target))
        {
            attempt++;
            target = Path.Combine(parent, $".twig-legacy-{stamp}-{attempt}");
            if (attempt > 32) return NativeResults.Fail<string>(AttachmentStorageFailure.LegacyLayoutArchiveFailed);
        }
        try
        {
            Directory.Move(twigDir, target);
            return NativeResults.Ok(target);
        }
        catch (IOException) { return NativeResults.Fail<string>(AttachmentStorageFailure.LegacyLayoutArchiveFailed); }
        catch (UnauthorizedAccessException) { return NativeResults.Fail<string>(AttachmentStorageFailure.LegacyLayoutArchiveFailed); }
    }
}

internal static class AdoWorkItemUrlValidator
{
    public static bool OriginMatches(string? url, string? organization, string? project)
    {
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(organization) || string.IsNullOrEmpty(project))
            return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("https" or "http")) return false;

        var orgSlug = OrganizationNormalizer.ToSlug(organization);
        var host = uri.Host;
        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (string.Equals(host, "dev.azure.com", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                && string.Equals(segments[0], orgSlug, StringComparison.OrdinalIgnoreCase)
                && string.Equals(segments[1], project, StringComparison.OrdinalIgnoreCase);
        }

        const string legacySuffix = ".visualstudio.com";
        if (host.EndsWith(legacySuffix, StringComparison.OrdinalIgnoreCase))
        {
            var orgFromHost = host[..^legacySuffix.Length];
            return string.Equals(orgFromHost, orgSlug, StringComparison.OrdinalIgnoreCase)
                && segments.Length >= 1
                && string.Equals(segments[0], project, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    public static string BuildWorkItemUrl(string organization, string project, int workItemId)
    {
        var slug = OrganizationNormalizer.ToSlug(organization);
        return $"https://dev.azure.com/{Uri.EscapeDataString(slug)}/{Uri.EscapeDataString(project)}/_workitems/edit/{workItemId}";
    }
}
