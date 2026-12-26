using System.Collections.Concurrent;

namespace Blocks.Genesis;

/// <summary>
/// <see cref="IMemberAccess"/> over <see cref="IMemberRowReader"/>, with a short in-process cache of member answers.
/// </summary>
/// <remarks>
/// No shared (Redis) cache: blocks-os writes membership rows in several places, and each would have to clear it. A removed
/// action can therefore keep working for up to <see cref="CacheLifetime"/> in each process.
/// </remarks>
internal sealed class MemberAccessService : IMemberAccess
{
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);
    internal const int MaxCachedMemberships = 10_000;

    private readonly IMemberRowReader _reader;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxEntries;

    // Insertion order, oldest first, so the oldest entry is the one dropped when the cache is full.
    private readonly LinkedList<CacheEntry> _order = new();
    private readonly Dictionary<MembershipKey, LinkedListNode<CacheEntry>> _entries = new();
    private readonly object _gate = new();

    // One read per person and environment at a time; parallel cold requests wait for the same read.
    private readonly ConcurrentDictionary<MembershipKey, Lazy<Task<MemberAccess>>> _inFlight = new();

    public MemberAccessService(IMemberRowReader reader, TimeProvider timeProvider, int maxEntries = MaxCachedMemberships)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _maxEntries = maxEntries;
    }

    internal int CachedCount
    {
        get { lock (_gate) { return _entries.Count; } }
    }

    public Task<MemberAccess> GetAsync(string tenantId, string userId, bool fresh = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(userId))
        {
            return Task.FromResult(MemberAccess.NotMember);
        }

        var key = new MembershipKey(tenantId, userId);
        if (fresh)
        {
            return ReadAndStoreAsync(key, cancellationToken);
        }

        if (TryGetCached(key, out var cached))
        {
            return Task.FromResult(cached);
        }

        var read = _inFlight.GetOrAdd(key, k => new Lazy<Task<MemberAccess>>(() => ReadSharedAsync(k)));
        return read.Value.WaitAsync(cancellationToken);
    }

    // Not cancelled by any one caller: other requests may be waiting for it.
    private async Task<MemberAccess> ReadSharedAsync(MembershipKey key)
    {
        try
        {
            return await ReadAndStoreAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private async Task<MemberAccess> ReadAndStoreAsync(MembershipKey key, CancellationToken cancellationToken)
    {
        var rows = await _reader.ReadAsync(key.TenantId, key.UserId, cancellationToken).ConfigureAwait(false);
        var access = MemberAccess.FromRows(rows);

        lock (_gate)
        {
            Remove(key);
            if (access.IsMember)
            {
                // Positive answers only: a person who accepts an invitation is admitted on the next request.
                while (_entries.Count >= _maxEntries && _order.First is { } oldest)
                {
                    Remove(oldest.Value.Key);
                }

                _entries[key] = _order.AddLast(new CacheEntry(key, access, _timeProvider.GetUtcNow() + CacheLifetime));
            }
        }

        return access;
    }

    private bool TryGetCached(MembershipKey key, out MemberAccess access)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                if (node.Value.ExpiresAt > _timeProvider.GetUtcNow())
                {
                    access = node.Value.Access;
                    return true;
                }

                Remove(key);
            }
        }

        access = MemberAccess.NotMember;
        return false;
    }

    // Caller holds _gate.
    private void Remove(MembershipKey key)
    {
        if (_entries.Remove(key, out var node))
        {
            _order.Remove(node);
        }
    }

    private readonly record struct MembershipKey(string TenantId, string UserId);

    private sealed record CacheEntry(MembershipKey Key, MemberAccess Access, DateTimeOffset ExpiresAt);
}
