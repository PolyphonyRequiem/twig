using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Twig.Core;
using Twig.Infrastructure.Auth;
using Twig.Infrastructure.Services;

namespace Twig.Server.Definitions;

internal sealed record CoreBenchConnection(NativeSourceStamp Source, CoreWorkspaceFactory Factory)
{
    internal BenchRoute Route => new(Source.Connection, $"{Source.StoreInstance:D}:{Source.AuthorityStamp}:{Source.PrincipalId}");
}

internal sealed record CoreBenchAdmissions(Connection? Binding, ImmutableArray<CoreBenchConnection> Eligible);

/// <summary>Composes capture-only reads over connections admitted by the consuming owner for the authenticated actor.</summary>
internal sealed class CoreBenchMembershipProvider(
    Func<Guid, BenchResource, CancellationToken, Task<Result<CoreBenchAdmissions>>> admit) : IBenchMembershipProvider
{
    public async Task<Result<BenchRoutes>> RoutesAsync(Guid actor, BenchResource resource, CancellationToken ct)
    {
        var admissions = await ReadAdmissionsAsync(actor, resource, ct);
        return admissions.IsSuccess ? Result<BenchRoutes>.Ok(Routes(admissions.Value)) : Result<BenchRoutes>.Fail(admissions.Error);
    }

    public Task<Result<bool>> AuthorizeAsync(Guid actor, SelectedBenchRoute route, CancellationToken ct) =>
        WithWorkspaceAsync(actor, route, workspace => workspace.ValidateReadAccessAsync(ct), ct);

    public Task<Result<QueryPage>> ReadAsync(Guid actor, SelectedBenchRoute route, BenchSelector selector,
        string? continuation, CancellationToken ct) =>
        WithWorkspaceAsync(actor, route, async workspace =>
        {
            switch (selector)
            {
                case BenchSelector.All:
                    return await workspace.ObserveQueryPageAsync(new(QueryKind.All), continuation, ct);
                case BenchSelector.Pin pin when continuation is null:
                    var connection = route.Route.Connection;
                    var key = ItemKey.Remote(connection.Provider, connection.ResourceScope, pin.NativeId);
                    var page = await workspace.ObserveItemsAsync([key], ct);
                    // A generic 404 does not distinguish an absent item from a hidden item.
                    return !page.IsSuccess && page.Error.Code == ErrorCode.NotFound
                        && page.Error.Evidence.Contains($"authority-absent:{pin.NativeId}")
                        ? Result<QueryPage>.Ok(new([], [], null, true)) : page;
                case BenchSelector.SavedQuery query when continuation is null:
                    var browse = await workspace.ObservePlanningBrowseAsync(null, PlanningSourceKind.SavedQuery,
                        query.QueryId.ToString("D"), null, ct);
                    return browse.IsSuccess ? Result<QueryPage>.Ok(browse.Value.Page) : Result<QueryPage>.Fail(browse.Error);
                case BenchSelector.Pin or BenchSelector.SavedQuery:
                    return Result<QueryPage>.Fail(ErrorCode.Partial, "This selector cannot resume an incomplete page.");
                default:
                    throw new InvalidDataException("Unknown Bench selector.");
            }
        }, ct);

    public async Task<Result<bool>> ValidateItemsAsync(Guid actor, SelectedBenchRoute route, ImmutableArray<ItemKey> keys, CancellationToken ct)
    {
        foreach (var batch in keys.Chunk(100))
        {
            var read = await WithWorkspaceAsync(actor, route, workspace => workspace.ObserveItemsAsync([.. batch], ct), ct);
            if (!read.IsSuccess) return Result<bool>.Fail(read.Error);
            if (!read.Value.Complete || read.Value.Continuation is not null
                || read.Value.Items.Length != batch.Length || !batch.ToHashSet().SetEquals(read.Value.Items.Select(i => i.Key)))
                return Result<bool>.Fail(ErrorCode.Partial, "The provider did not revalidate the exact items.");
        }
        return Result<bool>.Ok(true);
    }

    private async Task<Result<T>> WithWorkspaceAsync<T>(Guid actor, SelectedBenchRoute route,
        Func<CoreWorkspace, Task<Result<T>>> operation, CancellationToken ct)
    {
        var selected = await AdmitSelectedAsync(actor, route, ct);
        if (!selected.IsSuccess) return Result<T>.Fail(selected.Error);
        var allowed = selected.Value;
        try
        {
            var opened = await allowed.Factory.OpenAsync(ct, allowed.Source.StoreInstance);
            if (!opened.IsSuccess) return Result<T>.Fail(opened.Error);
            using var handle = opened.Value;
            if (handle.Source != allowed.Source)
                return Result<T>.Fail(ErrorCode.Conflict, "The exact admitted provider authority changed.");
            var current = await allowed.Factory.AdmitSourceAsync(handle, ct);
            if (!current.IsSuccess) return Result<T>.Fail(current.Error);
            if (!current.Value) return Result<T>.Fail(ErrorCode.PolicyViolation, "The exact provider authority is no longer admitted.");
            // Opening and admitting the workspace can await I/O. Recheck the selection at dispatch.
            var stillSelected = await AdmitSelectedAsync(actor, route, ct);
            if (!stillSelected.IsSuccess) return Result<T>.Fail(stillSelected.Error);
            if (stillSelected.Value.Source != handle.Source)
                return Result<T>.Fail(ErrorCode.Conflict, "The exact admitted provider authority changed.");
            ct.ThrowIfCancellationRequested();
            return await operation(handle.Workspace);
        }
        catch (ConnectionBindingResolutionException)
        {
            return Result<T>.Fail(ErrorCode.Unavailable, "The admitted provider connection could not be established.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            return Result<T>.Fail(ErrorCode.StorageUnavailable, "The admitted provider workspace is unavailable.");
        }
    }

    private async Task<Result<CoreBenchConnection>> AdmitSelectedAsync(Guid actor, SelectedBenchRoute expected, CancellationToken ct)
    {
        var connection = expected.Route.Connection;
        var resource = new BenchResource(connection.Provider.Value, connection.ResourceScope);
        var admissions = await ReadAdmissionsAsync(actor, resource, ct);
        if (!admissions.IsSuccess) return Result<CoreBenchConnection>.Fail(admissions.Error);
        var selection = Routes(admissions.Value).Select(resource);
        if (selection is BenchRouteRefusal { Reason: BenchFailure.Denied })
            return Result<CoreBenchConnection>.Fail(ErrorCode.PolicyViolation, "The actor's bound provider admission was denied.");
        if (selection is BenchRouteRefusal { Reason: BenchFailure.Incomplete })
            return Result<CoreBenchConnection>.Fail(ErrorCode.Partial, "The actor's provider admissions are incomplete.");
        if (selection != expected)
            return Result<CoreBenchConnection>.Fail(ErrorCode.Conflict, "The actor's selected provider route changed.");
        var matches = admissions.Value.Eligible.Where(candidate => candidate.Route == expected.Route).Distinct().Take(2).ToArray();
        return matches is [var allowed] ? Result<CoreBenchConnection>.Ok(allowed)
            : Result<CoreBenchConnection>.Fail(ErrorCode.PolicyViolation, "The actor's exact provider admission is unavailable.");
    }

    private async Task<Result<CoreBenchAdmissions>> ReadAdmissionsAsync(Guid actor, BenchResource resource, CancellationToken ct)
    {
        var admissions = await admit(actor, resource, ct);
        return admissions.IsSuccess && (admissions.Value.Eligible.IsDefault || admissions.Value.Eligible.Any(candidate => candidate is null))
            ? Result<CoreBenchAdmissions>.Fail(ErrorCode.Partial, "The actor's provider admissions are incomplete.")
            : admissions;
    }

    private static BenchRoutes Routes(CoreBenchAdmissions admissions) =>
        new(admissions.Binding, admissions.Eligible.Select(candidate => candidate.Route).ToImmutableArray());
}

internal sealed class LocalBenchDefinitionSource(BenchDefinitionStore store) : IBenchDefinitionSource
{
    public Task<Result<BenchDefinition>> ReadAsync(Guid actor, BenchKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return Task.FromResult(key.Authority == store.Authority && store.Read(actor, key.Id) is { } definition
                ? Result<BenchDefinition>.Ok(definition)
                : Result<BenchDefinition>.Fail(ErrorCode.NotFound, "No accessible Bench matches the key."));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException)
        {
            return Task.FromResult(Result<BenchDefinition>.Fail(ErrorCode.Unavailable, "The definition authority is unavailable."));
        }
    }

    public Task<BenchKnownDefinition?> ReadPermittedLastKnownAsync(Guid actor, BenchKey key, CancellationToken ct) =>
        Task.FromResult<BenchKnownDefinition?>(null);

    public Result<string> ReadRevisionForRelease(Guid actor, BenchKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return key.Authority == store.Authority && store.ReadReleaseRevision(actor, key.Id) is { } revision
                ? Result<string>.Ok(revision)
                : Result<string>.Fail(ErrorCode.NotFound, "No accessible Bench matches the key.");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException)
        {
            return Result<string>.Fail(ErrorCode.Unavailable, "The definition authority is unavailable.");
        }
    }
}
