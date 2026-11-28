using Twig.Core;

namespace Twig.Server.Definitions;

/// <summary>Optional, bounded cache of definitions observed under the exact actor; no provider data is retained.</summary>
internal sealed class CachedBenchDefinitionSource(
    IBenchDefinitionSource authority,
    Func<Guid, BenchKey, CancellationToken, Task<bool>> permitsLastKnown,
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
                {
                    entries.Remove(slot);
                    // A read already in flight cannot restore an observation after a withdrawal.
                    withdrawnThrough = Volatile.Read(ref sequence);
                }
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

    public async Task<BenchKnownDefinition?> ReadPermittedLastKnownAsync(Guid actor, BenchKey key, CancellationToken ct)
    {
        var slot = (actor, key);
        Entry entry;
        lock (gate)
        {
            if (!entries.TryGetValue(slot, out var candidate) || Expired(candidate)) return null;
            entry = candidate;
        }
        if (!await permitsLastKnown(actor, key, ct)) return null;
        ct.ThrowIfCancellationRequested();
        lock (gate)
            return entries.TryGetValue(slot, out var latest) && ReferenceEquals(latest, entry) && !Expired(entry)
                ? entry.Observation : null;
    }

    private bool Expired(Entry entry) => clock.GetElapsedTime(entry.Timestamp) >= maxAge;
}
