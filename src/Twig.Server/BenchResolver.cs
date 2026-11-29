using System.Collections.Immutable;
using Twig.Core;

namespace Twig.Server.Definitions;

internal sealed record BenchKey(Guid Authority, Guid Id);
internal sealed record BenchKnownDefinition(Guid Actor, BenchDefinition Definition, DateTimeOffset ObservedAt);

internal interface IBenchDefinitionSource
{
    Task<Result<BenchDefinition>> ReadAsync(Guid actor, BenchKey key, CancellationToken ct);
    Task<BenchKnownDefinition?> ReadPermittedLastKnownAsync(Guid actor, BenchKey key, CancellationToken ct);

    // Release evidence must be bounded and local; do not block on a remote definition refresh here.
    Result<string> ReadRevisionForRelease(Guid actor, BenchKey key, CancellationToken ct) =>
        Result<string>.Fail(ErrorCode.Unsupported, "The definition source cannot provide a release witness.");
    BenchKnownDefinition? ReadPermittedLastKnownForRelease(Guid actor, BenchKey key, CancellationToken ct) => null;
}

internal sealed record BenchRoute(Connection Connection, string AdmissionRevision);
internal sealed record BenchRoutes(Connection? Binding, ImmutableArray<BenchRoute> Eligible)
{
    internal BenchRouteSelection Select(BenchResource resource)
    {
        bool MatchesScope(Connection connection) => connection.Provider.Value == resource.Provider
            && connection.ResourceScope == resource.Scope;
        if (Eligible.IsDefault || Eligible.Any(route => route is null
            || !MatchesScope(route.Connection) || string.IsNullOrWhiteSpace(route.AdmissionRevision)))
            return new BenchRouteRefusal(BenchFailure.Incomplete);
        if (Binding is { } binding)
        {
            var matches = Eligible.Distinct().Where(route => route.Connection == binding).Take(2).ToArray();
            return matches is [var bound] ? new SelectedBenchRoute(bound, BenchRoutingMode.ExplicitBinding)
                : new BenchRouteRefusal(BenchFailure.Denied);
        }
        return Eligible.Distinct().Take(2).ToArray() switch
        {
            [] => new BenchRouteRefusal(BenchFailure.Unresolved),
            [var connection] => new SelectedBenchRoute(connection, BenchRoutingMode.SoleEligible),
            [_, _] => new BenchRouteRefusal(BenchFailure.Ambiguous),
            _ => throw new InvalidOperationException("Unexpected Bench route count.")
        };
    }
}

internal abstract record BenchRouteSelection;
internal enum BenchRoutingMode { ExplicitBinding = 1, SoleEligible }
internal sealed record SelectedBenchRoute(BenchRoute Route, BenchRoutingMode Mode) : BenchRouteSelection;
internal sealed record BenchRouteRefusal(BenchFailure Reason) : BenchRouteSelection;

internal interface IBenchMembershipProvider
{
    Task<Result<BenchRoutes>> RoutesAsync(Guid actor, BenchResource resource, CancellationToken ct);
    Task<Result<bool>> AuthorizeAsync(Guid actor, SelectedBenchRoute route, CancellationToken ct);
    Task<Result<QueryPage>> ReadAsync(Guid actor, SelectedBenchRoute route, BenchSelector selector,
        string? continuation, CancellationToken ct);
    Task<Result<bool>> ValidateItemsAsync(Guid actor, SelectedBenchRoute route, ImmutableArray<ItemKey> keys, CancellationToken ct);
}

internal enum BenchFailure { InvalidRequest = 1, Unresolved, Ambiguous, Denied, NotFound, Unavailable, Incomplete, Changed }

internal abstract record BenchDefinitionRead
{
    private BenchDefinitionRead() { }
    internal sealed record Current(BenchDefinition Definition) : BenchDefinitionRead;
    internal sealed record LastKnown(BenchKnownDefinition Observation) : BenchDefinitionRead;
    internal sealed record Refused(BenchFailure Reason) : BenchDefinitionRead;
}

internal abstract record BenchMembership
{
    private BenchMembership() { }
    internal sealed record Current(string Revision, ImmutableArray<ItemKey> Members) : BenchMembership;
    internal sealed record LastKnown(string Revision, DateTimeOffset ObservedAt, ImmutableArray<ItemKey> Members) : BenchMembership;
    internal sealed record Refused(BenchFailure Reason) : BenchMembership;
}

internal sealed class BenchResolver(IBenchDefinitionSource definitions, IBenchMembershipProvider provider)
{
    private const int MaxPagesPerRule = 128;
    internal const int MaxObservedKeys = 4096;

    internal async Task<BenchDefinitionRead> ReadDefinitionAsync(Guid actor, BenchKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (actor == Guid.Empty || key.Authority == Guid.Empty || key.Id == Guid.Empty)
            return new BenchDefinitionRead.Refused(BenchFailure.InvalidRequest);
        var current = await definitions.ReadAsync(actor, key, ct);
        if (current.IsSuccess)
            return Matches(current.Value, key)
                ? new BenchDefinitionRead.Current(current.Value)
                : new BenchDefinitionRead.Refused(BenchFailure.Incomplete);
        var reason = Failure(current.Error);
        if (reason == BenchFailure.Unavailable
            && await definitions.ReadPermittedLastKnownAsync(actor, key, ct) is { } known
            && Matches(known, actor, key))
            return new BenchDefinitionRead.LastKnown(known);
        return new BenchDefinitionRead.Refused(reason);
    }

    internal Task<BenchMembership> ResolveAsync(Guid actor, BenchKey key, ImmutableArray<BenchRule> workspaceExclusions,
        CancellationToken ct) => ResolveCoreAsync(actor, key, workspaceExclusions, null, ct);

    internal Task<BenchMembership> ResolveLastKnownAsync(Guid actor, BenchKey key, string revision,
        ImmutableArray<BenchRule> workspaceExclusions, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(revision)
            ? Task.FromResult<BenchMembership>(new BenchMembership.Refused(BenchFailure.InvalidRequest))
            : ResolveCoreAsync(actor, key, workspaceExclusions, revision, ct);

    private async Task<BenchMembership> ResolveCoreAsync(Guid actor, BenchKey key,
        ImmutableArray<BenchRule> workspaceExclusions, string? lastKnownRevision, CancellationToken ct)
    {
        static BenchMembership Refuse(BenchFailure reason) => new BenchMembership.Refused(reason);
        if (workspaceExclusions.IsDefault || workspaceExclusions.Length > 256
            || workspaceExclusions.Any(rule => rule is null || rule.Effect != BenchRuleEffect.Exclude))
            return Refuse(BenchFailure.InvalidRequest);
        var observed = await ReadDefinitionAsync(actor, key, ct);
        BenchDefinition definition;
        BenchKnownDefinition? lastKnown = null;
        switch (observed)
        {
            case BenchDefinitionRead.Current current when lastKnownRevision is null:
                definition = current.Definition;
                break;
            case BenchDefinitionRead.Current:
                return Refuse(BenchFailure.Changed);
            case BenchDefinitionRead.LastKnown { Observation: var known } when known.Definition.Revision == lastKnownRevision:
                lastKnown = known;
                definition = known.Definition;
                break;
            case BenchDefinitionRead.LastKnown:
                return Refuse(lastKnownRevision is null ? BenchFailure.Unavailable : BenchFailure.Changed);
            case BenchDefinitionRead.Refused refused:
                return Refuse(refused.Reason);
            default:
                throw new InvalidOperationException("Unknown Bench definition outcome.");
        }

        var resources = definition.Content.Rules.Select(rule => rule.Resource).ToHashSet();
        var rules = RulesWithWorkspaceExclusions(definition, workspaceExclusions);
        var routes = new Dictionary<BenchResource, SelectedBenchRoute>();
        foreach (var resource in resources)
        {
            var selection = await SelectAsync(actor, resource, ct);
            if (selection is BenchRouteRefusal failure) return Refuse(failure.Reason);
            if (selection is not SelectedBenchRoute route) throw new InvalidOperationException("Unknown Bench routing outcome.");
            var authorized = await provider.AuthorizeAsync(actor, route, ct);
            if (!authorized.IsSuccess || !authorized.Value)
                return Refuse(authorized.IsSuccess ? BenchFailure.Denied : Failure(authorized.Error));
            routes.Add(resource, route);
        }

        Task<Result<QueryPage>> ReadPage(SelectedBenchRoute route, BenchSelector selector, string? cursor, CancellationToken token) =>
            provider.ReadAsync(actor, route, selector, cursor, token);
        var evaluated = await CaptureRulesAsync(rules, routes, ReadPage, ct);
        if (!evaluated.IsSuccess) return Refuse(Failure(evaluated.Error));
        var captured = evaluated.Value;

        var refreshed = await ReadDefinitionAsync(actor, key, ct);
        switch (refreshed)
        {
            case BenchDefinitionRead.Current current when lastKnown is null && current.Definition.Revision == definition.Revision:
                break;
            case BenchDefinitionRead.LastKnown cached when lastKnown is not null
                && cached.Observation.Definition.Revision == definition.Revision
                && cached.Observation.ObservedAt == lastKnown.ObservedAt:
                break;
            case BenchDefinitionRead.Refused refused:
                return Refuse(refused.Reason);
            case BenchDefinitionRead.Current or BenchDefinitionRead.LastKnown:
                return Refuse(BenchFailure.Changed);
            default:
                throw new InvalidOperationException("Unknown Bench definition outcome.");
        }

        // The authority refresh can await I/O while provider access is withdrawn.
        foreach (var ((route, selector), observedKeys) in captured.SavedQueries)
        {
            var read = await ObserveSelectorAsync(route, selector, ReadPage, ct);
            if (!read.IsSuccess) return Refuse(Failure(read.Error));
            if (!observedKeys.SetEquals(read.Value.Keys)) return Refuse(BenchFailure.Changed);
        }

        foreach (var original in routes.Values)
        {
            var keys = captured.ObservedKeys.Where(key => key.BelongsTo(original.Route.Connection)).ToImmutableArray();
            if (!keys.IsEmpty)
            {
                var readable = await provider.ValidateItemsAsync(actor, original, keys, ct);
                if (!readable.IsSuccess || !readable.Value)
                    return Refuse(readable.IsSuccess ? BenchFailure.Denied : Failure(readable.Error));
            }
            var authorized = await provider.AuthorizeAsync(actor, original, ct);
            if (!authorized.IsSuccess || !authorized.Value)
                return Refuse(authorized.IsSuccess ? BenchFailure.Denied : Failure(authorized.Error));
        }
        foreach (var (resource, original) in routes)
        {
            var selection = await SelectAsync(actor, resource, ct);
            if (selection is BenchRouteRefusal { Reason: BenchFailure.Denied or BenchFailure.Unavailable } failure)
                return Refuse(failure.Reason);
            if (selection != original) return Refuse(BenchFailure.Changed);
        }

        ct.ThrowIfCancellationRequested();
        if (CheckDefinitionForRelease(actor, key, definition.Revision, lastKnown, ct) is { } stale)
            return Refuse(stale);
        ct.ThrowIfCancellationRequested();
        return lastKnown is null
            ? new BenchMembership.Current(definition.Revision, captured.Members)
            : new BenchMembership.LastKnown(definition.Revision, lastKnown.ObservedAt, captured.Members);
    }

    internal static IEnumerable<BenchRule> RulesWithWorkspaceExclusions(BenchDefinition definition,
        ImmutableArray<BenchRule> workspaceExclusions)
    {
        var resources = definition.Content.Rules.Select(rule => rule.Resource).ToHashSet();
        return definition.Content.Rules.Concat(workspaceExclusions.Where(rule => resources.Contains(rule.Resource))).Distinct();
    }

    internal sealed record RuleCapture(ImmutableArray<ItemKey> Members, ImmutableArray<ItemKey> ObservedKeys,
        Dictionary<(SelectedBenchRoute Route, BenchSelector Selector), HashSet<ItemKey>> SavedQueries);

    internal static async Task<Result<RuleCapture>> CaptureRulesAsync(IEnumerable<BenchRule> rules,
        IReadOnlyDictionary<BenchResource, SelectedBenchRoute> routes,
        Func<SelectedBenchRoute, BenchSelector, string?, CancellationToken, Task<Result<QueryPage>>> readPage, CancellationToken ct)
    {
        static Result<RuleCapture> Incomplete() =>
            Result<RuleCapture>.Fail(ErrorCode.Partial, "The provider did not return consistent complete membership.");
        var members = new HashSet<ItemKey>();
        var excluded = new HashSet<ItemKey>();
        var absent = new HashSet<ItemKey>();
        var revisions = new Dictionary<ItemKey, Revision>();
        var savedQueries = new Dictionary<(SelectedBenchRoute, BenchSelector), HashSet<ItemKey>>();
        foreach (var rule in rules)
        {
            if (!routes.TryGetValue(rule.Resource, out var route))
                return Result<RuleCapture>.Fail(ErrorCode.PolicyViolation, "No route is admitted for a selector.");
            var selected = rule.Effect switch
            {
                BenchRuleEffect.Include => members,
                BenchRuleEffect.Exclude => excluded,
                _ => throw new InvalidDataException("Unknown Bench rule effect.")
            };
            var read = await ObserveSelectorAsync(route, rule.Selector, readPage, ct);
            if (!read.IsSuccess) return Result<RuleCapture>.Fail(read.Error);
            if (read.Value.Count == 0 && PinKey(route.Route, rule.Selector) is { } missing)
            {
                if (revisions.ContainsKey(missing)) return Incomplete();
                absent.Add(missing);
            }
            foreach (var (item, revision) in read.Value)
            {
                if (absent.Contains(item) || revisions.TryGetValue(item, out var previous) && previous != revision)
                    return Incomplete();
                revisions[item] = revision;
                if (revisions.Count > MaxObservedKeys) return Incomplete();
                selected.Add(item);
            }
            if (rule.Selector is BenchSelector.SavedQuery)
            {
                var source = (route, rule.Selector);
                if (savedQueries.TryGetValue(source, out var previouslyObserved))
                {
                    if (!previouslyObserved.SetEquals(read.Value.Keys))
                        return Result<RuleCapture>.Fail(ErrorCode.Conflict, "A saved query changed during capture.");
                }
                else savedQueries.Add(source, read.Value.Keys.ToHashSet());
            }
        }
        members.ExceptWith(excluded);
        return Result<RuleCapture>.Ok(new(members.OrderBy(item => item.Provider?.Value, StringComparer.Ordinal)
            .ThenBy(item => item.ResourceScope, StringComparer.Ordinal)
            .ThenBy(item => item.NativeId, StringComparer.Ordinal).ToImmutableArray(), [.. revisions.Keys], savedQueries));
    }

    private BenchFailure? CheckDefinitionForRelease(Guid actor, BenchKey key, string revision, BenchKnownDefinition? lastKnown,
        CancellationToken ct)
    {
        var current = definitions.ReadRevisionForRelease(actor, key, ct);
        if (current.IsSuccess)
            return lastKnown is null && current.Value == revision ? null : BenchFailure.Changed;
        if (current.Error.Code == ErrorCode.Unsupported) return BenchFailure.Unavailable;
        var failure = Failure(current.Error);
        if (failure != BenchFailure.Unavailable || lastKnown is null) return failure;
        if (definitions.ReadPermittedLastKnownForRelease(actor, key, ct) is not { } known || !Matches(known, actor, key))
            return BenchFailure.Unavailable;
        return known.Definition.Revision == revision && known.ObservedAt == lastKnown.ObservedAt ? null : BenchFailure.Changed;
    }

    private static async Task<Result<Dictionary<ItemKey, Revision>>> ObserveSelectorAsync(SelectedBenchRoute route,
        BenchSelector selector, Func<SelectedBenchRoute, BenchSelector, string?, CancellationToken, Task<Result<QueryPage>>> readPage,
        CancellationToken ct)
    {
        static Result<Dictionary<ItemKey, Revision>> Incomplete() =>
            Result<Dictionary<ItemKey, Revision>>.Fail(ErrorCode.Partial, "The provider did not return a complete selector result.");
        var pin = PinKey(route.Route, selector);
        var items = new Dictionary<ItemKey, Revision>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            ct.ThrowIfCancellationRequested();
            var result = await readPage(route, selector, cursor, ct);
            if (!result.IsSuccess) return Result<Dictionary<ItemKey, Revision>>.Fail(result.Error);
            var page = result.Value;
            if (page.Items.IsDefault || page.Complete != (page.Continuation is null)
                || page.Continuation is { } next && (next.Length > 4096 || string.IsNullOrWhiteSpace(next)
                    || cursors.Count >= MaxPagesPerRule - 1 || !cursors.Add(next))
                || pin is not null && (!page.Complete || page.Items.Length > 1))
                return Incomplete();
            foreach (var item in page.Items)
                if (item is null || !item.Key.BelongsTo(route.Route.Connection) || pin is not null && item.Key != pin
                    || item.Revision is not { } revision || !items.TryAdd(item.Key, revision) || items.Count > MaxObservedKeys)
                    return Incomplete();
            cursor = page.Continuation;
        } while (cursor is not null);
        return Result<Dictionary<ItemKey, Revision>>.Ok(items);
    }

    internal static ItemKey? PinKey(BenchRoute route, BenchSelector selector) => selector is BenchSelector.Pin pin
        ? ItemKey.Remote(route.Connection.Provider, route.Connection.ResourceScope, pin.NativeId) : null;

    private async Task<BenchRouteSelection> SelectAsync(Guid actor, BenchResource resource, CancellationToken ct)
    {
        var result = await provider.RoutesAsync(actor, resource, ct);
        return result.IsSuccess ? result.Value.Select(resource) : new BenchRouteRefusal(Failure(result.Error));
    }

    private static bool Matches(BenchDefinition definition, BenchKey key) =>
        definition.Authority == key.Authority && definition.Id == key.Id
        && !string.IsNullOrWhiteSpace(definition.Revision) && !definition.Content.Rules.IsDefault;

    private static bool Matches(BenchKnownDefinition observation, Guid actor, BenchKey key) =>
        observation.Actor == actor && observation.ObservedAt != default && Matches(observation.Definition, key);

    internal static BenchFailure Failure(Error error) => error.Code switch
    {
        ErrorCode.InvalidInput => BenchFailure.InvalidRequest,
        ErrorCode.NotFound => BenchFailure.NotFound,
        ErrorCode.PolicyViolation => BenchFailure.Denied,
        ErrorCode.Unavailable or ErrorCode.StorageUnavailable => BenchFailure.Unavailable,
        ErrorCode.Unsupported or ErrorCode.Partial or ErrorCode.Indeterminate => BenchFailure.Incomplete,
        ErrorCode.Conflict or ErrorCode.SchemaChanged or ErrorCode.DigestMismatch => BenchFailure.Changed,
        _ => throw new InvalidDataException("Unknown Bench source outcome.")
    };
}
