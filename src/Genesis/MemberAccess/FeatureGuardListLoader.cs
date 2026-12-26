using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blocks.Genesis;

/// <summary>
/// Keeps the service's <see cref="ProjectFeatureGuards"/> document in memory: read when the application has started,
/// then every 5 minutes; until the first success, every 30 seconds.
/// </summary>
/// <remarks>
/// A successful read replaces the list as a whole. A read that throws or does not parse, or finds no document, keeps the
/// last good copy (none before the first success, so members without full access are refused with
/// <c>ListNotLoaded</c>). A failed read never stops the service. After the first success the document is compared with
/// the application's endpoints and the differences are logged once.
/// </remarks>
internal sealed class FeatureGuardListLoader : IDisposable
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    private readonly IKeyValueStore _store;
    private readonly IBlocksSecret _blocksSecret;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly object _timerGate = new();

    private FeatureGuardList? _current;
    private bool? _lastFound;
    private ITimer? _timer;
    private Func<IEnumerable<Endpoint>> _endpoints = () => [];
    private bool _disposed;

    public FeatureGuardListLoader(IKeyValueStore store, IBlocksSecret blocksSecret, TimeProvider timeProvider, ILogger? logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _blocksSecret = blocksSecret ?? throw new ArgumentNullException(nameof(blocksSecret));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>The last good list, or null when no document has been read yet.</summary>
    public FeatureGuardList? Current => Volatile.Read(ref _current);

    /// <summary>The exact key looked for.</summary>
    public string Key => ProjectFeatureGuards.Key(_blocksSecret.ServiceName ?? string.Empty);

    /// <summary>Starts the reads; the first one runs now. Later calls do nothing.</summary>
    public void Start(Func<IEnumerable<Endpoint>> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        lock (_timerGate)
        {
            if (_timer is not null || _disposed)
            {
                return;
            }

            _endpoints = endpoints;
            _timer = _timeProvider.CreateTimer(_ => _ = RunAsync(), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task RunAsync()
    {
        try
        {
            await LoadOnceAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lock (_timerGate)
            {
                // One-shot timer, armed again after each read (whatever happened), so two reads never overlap.
                _timer?.Change(Current is null ? RetryInterval : RefreshInterval, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>Reads the document once. True when a document was read and is now in use.</summary>
    internal async Task<bool> LoadOnceAsync(CancellationToken cancellationToken)
    {
        var key = Key;
        ProjectFeatureGuards? document;
        try
        {
            document = await _store.GetAsync<ProjectFeatureGuards>(key, impersonated: false, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A failed read (database or parse error) never stops the service; the last good copy stays.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            MemberAccessLog.ListReadFailed(_logger, key, ex.GetType().Name, Current is not null);
            return false;
        }

        if (document is null)
        {
            if (_lastFound != false)
            {
                MemberAccessLog.ListMissing(_logger, key, Current is not null);
            }

            _lastFound = false;
            return false;
        }

        var list = FeatureGuardList.Compile(document);
        var first = Current is null;
        Volatile.Write(ref _current, list);
        if (_lastFound != true)
        {
            MemberAccessLog.ListFound(_logger, key, list.Count);
        }

        _lastFound = true;
        if (first)
        {
            Compare(list, SafeEndpoints());
        }

        return true;
    }

    private List<Endpoint> SafeEndpoints()
    {
        try
        {
            return _endpoints().ToList();
        }
#pragma warning disable CA1031 // The comparison is advice in the log; it must not fail the read.
        catch (Exception)
#pragma warning restore CA1031
        {
            return [];
        }
    }

    /// <summary>Logs each covered endpoint the list does not open, and each list entry that matches no endpoint.</summary>
    internal void Compare(FeatureGuardList list, IReadOnlyList<Endpoint> endpoints)
    {
        foreach (var endpoint in endpoints)
        {
            if (!MemberAccessEndpoints.IsCovered(endpoint) || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            {
                continue;
            }

            foreach (var entry in MissingEntries(list, endpoint))
            {
                MemberAccessLog.EndpointNotListed(_logger, endpoint.DisplayName ?? "-", entry);
            }
        }

        foreach (var entry in list.RouteEntries.Where(e => !endpoints.Any(ep => RouteEntryMatches(e, ep))))
        {
            MemberAccessLog.EntryUnmatched(_logger, entry);
        }

        foreach (var name in list.NameEntries.Where(n => !endpoints.Any(ep => string.Equals(MemberAccessEndpoints.ProtectedName(ep), n, StringComparison.Ordinal))))
        {
            MemberAccessLog.EntryUnmatched(_logger, name);
        }
    }

    // The exact entries to add so every method of the endpoint is listed. Empty when it is listed.
    private static List<string> MissingEntries(FeatureGuardList list, Endpoint endpoint)
    {
        var name = MemberAccessEndpoints.ProtectedName(endpoint);
        var route = MemberAccessEndpoints.RouteText(endpoint);
        if ((name is not null && list.HasName(name)) || (route is not null && list.HasRoute(FeatureGuardList.AnyMethod, route)))
        {
            return [];
        }

        if (route is null)
        {
            return [name ?? "-"];
        }

        var methods = MemberAccessEndpoints.Methods(endpoint);
        if (methods.Count == 0)
        {
            return [FeatureGuardList.RouteEntry(FeatureGuardList.AnyMethod, route)];
        }

        return methods
            .Where(m => !list.HasRoute(m, route))
            .Select(m => FeatureGuardList.RouteEntry(m.ToUpperInvariant(), route))
            .ToList();
    }

    private static bool RouteEntryMatches(string entry, Endpoint endpoint)
    {
        var route = MemberAccessEndpoints.RouteText(endpoint);
        if (route is null)
        {
            return false;
        }

        var space = entry.IndexOf(' ', StringComparison.Ordinal);
        var method = entry[..space];
        if (!string.Equals(entry[(space + 1)..], "/" + route, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var methods = MemberAccessEndpoints.Methods(endpoint);
        return string.Equals(method, FeatureGuardList.AnyMethod, StringComparison.OrdinalIgnoreCase)
            || methods.Count == 0
            || methods.Contains(method, StringComparer.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        lock (_timerGate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
