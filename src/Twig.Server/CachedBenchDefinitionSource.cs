using Twig.Core;

namespace Twig.Server.Definitions;

/// <summary>Optional, bounded cache of definitions observed under the exact actor; no provider data is retained.</summary>
internal sealed class CachedBenchDefinitionSource(
    IBenchDefinitionSource authority,
    Func<Guid, BenchKey, bool> permitsLastKnown,
    TimeSpan maxAge,
    TimeProvider clock) : IBenchDefinitionSource
{
    private const int Capacity = 256;
    private sealed record Entry(BenchKnownDefinition Observation, long Started, long Timestamp);
    private readonly Dictionary<(Guid Actor, BenchKey Key), Entry> entries = [];
    private readonly object gate = new();
    private long sequence;
    private long withdrawnThrough;

    public async Task<Result<BenchDefinition>> ReadAsync(Guid actor, BenchKey key, CancellationToken ct)
    {
        var started = Interlocked.Increment(ref sequence);
        var read = await authority.ReadAsync(actor, key, ct);
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var slot = (actor, key);
            if (!read.IsSuccess)
            {
                if (read.Error.Code is ErrorCode.NotFound or ErrorCode.PolicyViolation)
                    Withdraw(slot);
                return read;
            }
            if (maxAge <= TimeSpan.Zero || started <= withdrawnThrough
                || entries.TryGetValue(slot, out var latest) && latest.Started > started)
                return read;
            if (entries.Count == Capacity && !entries.ContainsKey(slot))
                entries.Remove(entries.MinBy(pair => pair.Value.Started).Key);
            entries[slot] = new(new(actor, read.Value, clock.GetUtcNow()), started, clock.GetTimestamp());
            return read;
        }
    }

    public Result<string> ReadRevisionForRelease(Guid actor, BenchKey key, CancellationToken ct)
    {
        var current = authority.ReadRevisionForRelease(actor, key, ct);
        lock (gate)
        {
            var slot = (actor, key);
            if (!current.IsSuccess && current.Error.Code is ErrorCode.NotFound or ErrorCode.PolicyViolation
                || current.IsSuccess && entries.TryGetValue(slot, out var entry)
                    && entry.Observation.Definition.Revision != current.Value)
                Withdraw(slot);
        }
        return current;
    }

    public Task<BenchKnownDefinition?> ReadPermittedLastKnownAsync(Guid actor, BenchKey key, CancellationToken ct) =>
        Task.FromResult(ReadPermittedLastKnownForRelease(actor, key, ct));

    public BenchKnownDefinition? ReadPermittedLastKnownForRelease(Guid actor, BenchKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var slot = (actor, key);
        Entry entry;
        lock (gate)
        {
            if (!entries.TryGetValue(slot, out var candidate) || Expired(candidate)) return null;
            entry = candidate;
        }
        if (!permitsLastKnown(actor, key)) return null;
        ct.ThrowIfCancellationRequested();
        lock (gate)
            return entries.TryGetValue(slot, out var latest) && ReferenceEquals(latest, entry) && !Expired(entry)
                ? entry.Observation : null;
    }

    private void Withdraw((Guid Actor, BenchKey Key) slot)
    {
        entries.Remove(slot);
        // A read already in flight cannot restore an observation after a withdrawal.
        withdrawnThrough = Volatile.Read(ref sequence);
    }

    private bool Expired(Entry entry) => clock.GetElapsedTime(entry.Timestamp) >= maxAge;
}
