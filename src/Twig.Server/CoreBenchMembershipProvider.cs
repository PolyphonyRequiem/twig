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
        var admissions = await admit(actor, resource, ct);
        if (!admissions.IsSuccess) return Result<BenchRoutes>.Fail(admissions.Error);
        if (admissions.Value.Eligible.IsDefault || admissions.Value.Eligible.Any(candidate => candidate is null))
            return Result<BenchRoutes>.Fail(ErrorCode.Partial, "The actor's provider admissions are incomplete.");
        return Result<BenchRoutes>.Ok(new(admissions.Value.Binding, admissions.Value.Eligible.Select(c => c.Route).ToImmutableArray()));
    }

    public Task<Result<bool>> AuthorizeAsync(Guid actor, BenchRoute route, CancellationToken ct) =>
        WithWorkspaceAsync(actor, route, workspace => workspace.ValidateReadAccessAsync(ct), ct);

    public Task<Result<QueryPage>> ReadAsync(Guid actor, BenchRoute route, BenchSelector selector,
        string? continuation, CancellationToken ct) =>
        WithWorkspaceAsync(actor, route, async workspace =>
        {
            switch (selector)
            {
                case BenchSelector.All:
                    return await workspace.ObserveQueryPageAsync(new(QueryKind.All), continuation, ct);
                case BenchSelector.Pin pin when continuation is null:
                    var key = ItemKey.Remote(route.Connection.Provider, route.Connection.ResourceScope, pin.NativeId);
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

    public Task<Result<bool>> ValidateItemsAsync(Guid actor, BenchRoute route, ImmutableArray<ItemKey> keys, CancellationToken ct) =>
        WithWorkspaceAsync(actor, route, async workspace =>
        {
            foreach (var batch in keys.Chunk(100))
            {
                var read = await workspace.ObserveItemsAsync([.. batch], ct);
                if (!read.IsSuccess) return Result<bool>.Fail(read.Error);
                if (!read.Value.Complete || read.Value.Continuation is not null
                    || read.Value.Items.Length != batch.Length || !batch.ToHashSet().SetEquals(read.Value.Items.Select(i => i.Key)))
                    return Result<bool>.Fail(ErrorCode.Partial, "The provider did not revalidate the exact items.");
            }
            return Result<bool>.Ok(true);
        }, ct);

    private async Task<Result<T>> WithWorkspaceAsync<T>(Guid actor, BenchRoute route,
        Func<CoreWorkspace, Task<Result<T>>> operation, CancellationToken ct)
    {
        var connection = route.Connection;
        var admissions = await admit(actor, new(connection.Provider.Value, connection.ResourceScope), ct);
        if (!admissions.IsSuccess) return Result<T>.Fail(admissions.Error);
        if (admissions.Value.Eligible.IsDefault || admissions.Value.Eligible.Any(candidate => candidate is null))
            return Result<T>.Fail(ErrorCode.Partial, "The actor's provider admissions are incomplete.");
        var matches = admissions.Value.Eligible.Where(candidate => candidate.Route == route).Distinct().Take(2).ToArray();
        if (matches is not [var allowed])
            return Result<T>.Fail(ErrorCode.PolicyViolation, "The actor's exact provider admission is unavailable.");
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
}
