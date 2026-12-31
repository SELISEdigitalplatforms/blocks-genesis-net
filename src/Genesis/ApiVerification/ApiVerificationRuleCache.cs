using Blocks.Genesis.Entities.Os;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Blocks.Genesis;

/// <summary>Reads every rule of one service from one environment's database.</summary>
internal interface IApiVerificationRuleReader
{
    /// <summary>Throws when the read fails or a rule cannot be parsed.</summary>
    Task<IReadOnlyList<ApiVerificationRule>> ReadAsync(string tenantId, string service, CancellationToken cancellationToken);
}

internal sealed class MongoApiVerificationRuleReader : IApiVerificationRuleReader
{
    private readonly IDbContextProvider _dbContextProvider;

    public MongoApiVerificationRuleReader(IDbContextProvider dbContextProvider)
    {
        _dbContextProvider = dbContextProvider ?? throw new ArgumentNullException(nameof(dbContextProvider));
    }

    public async Task<IReadOnlyList<ApiVerificationRule>> ReadAsync(string tenantId, string service, CancellationToken cancellationToken)
    {
        var documents = await _dbContextProvider
            .GetCollection<BsonDocument>(tenantId, ApiVerificationRule.CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq(nameof(ApiVerificationRule.Service), service))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // One rule that cannot be parsed fails the whole read, so the last good copy stays in use.
        return documents.Select(d => BsonSerializer.Deserialize<ApiVerificationRule>(d)).ToList();
    }
}

/// <summary>The rules of this service in one environment, by <see cref="ApiVerificationRule.KeyOf"/>.</summary>
internal sealed class ApiVerificationRuleSet
{
    private readonly Dictionary<string, ApiVerificationRule> _rules;

    public ApiVerificationRuleSet(IEnumerable<ApiVerificationRule> rules, string service)
    {
        _rules = new Dictionary<string, ApiVerificationRule>(StringComparer.Ordinal);

        // Ordered by ItemId so that two rows with the same key (blocks-os prevents it with a unique index) always give
        // the same answer. A rule that requires neither check counts as no rule.
        foreach (var rule in rules
                     .Where(r => string.Equals(r.Service, service, StringComparison.Ordinal) && (r.RequireCaptcha || r.RequireMfa))
                     .OrderBy(r => r.ItemId, StringComparer.Ordinal))
        {
            _rules.TryAdd(ApiVerificationRule.KeyOf(string.IsNullOrWhiteSpace(rule.ApiNameKey) ? rule.ApiName : rule.ApiNameKey), rule);
        }
    }

    public int Count => _rules.Count;

    public ApiVerificationRule? Find(string apiName) =>
        _rules.TryGetValue(ApiVerificationRule.KeyOf(apiName), out var rule) ? rule : null;
}

/// <summary>
/// Holds the rules of this service per environment: a copy is used for 30 seconds from the start of its read, parallel
/// callers share one read, a failed or slow read keeps the last good copy and is retried after 5 seconds.
/// </summary>
internal sealed class ApiVerificationRuleCache
{
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    internal const int MaxEnvironments = 10_000;

    private readonly IApiVerificationRuleReader _reader;
    private readonly string _service;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly int _maxEnvironments;

    // Insertion order, oldest first, so the oldest environment is the one dropped when the cache is full.
    private readonly LinkedList<Entry> _order = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public ApiVerificationRuleCache(
        IApiVerificationRuleReader reader,
        string service,
        TimeProvider timeProvider,
        ILogger logger,
        int maxEnvironments = MaxEnvironments)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _service = service ?? string.Empty;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEnvironments, 1);
        _maxEnvironments = maxEnvironments;
    }

    public string Service => _service;

    internal int CachedCount
    {
        get { lock (_gate) { return _entries.Count; } }
    }

    /// <summary>
    /// The rules of the environment, or null when there is no copy yet (the named endpoint then answers 503). Only the
    /// caller's wait is cancelled by <paramref name="cancellationToken"/>, never the shared read.
    /// </summary>
    public Task<ApiVerificationRuleSet?> GetAsync(string tenantId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        TaskCompletionSource<ApiVerificationRuleSet?> read;
        Entry entry;
        DateTimeOffset startedAt;
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            entry = GetOrAddEntry(tenantId);

            if (entry.Copy is not null && now < entry.CopyReadAt + CacheLifetime)
            {
                return Task.FromResult<ApiVerificationRuleSet?>(entry.Copy);
            }

            if (entry.InFlight is not null)
            {
                return entry.InFlight.WaitAsync(cancellationToken);
            }

            if (entry.RetryAt is { } retryAt && now < retryAt)
            {
                return Task.FromResult(entry.Copy);
            }

            read = new TaskCompletionSource<ApiVerificationRuleSet?>(TaskCreationOptions.RunContinuationsAsynchronously);
            entry.InFlight = read.Task;
            startedAt = now;
        }

        _ = ReadAsync(entry, tenantId, startedAt, read);
        return read.Task.WaitAsync(cancellationToken);
    }

    private async Task ReadAsync(Entry entry, string tenantId, DateTimeOffset startedAt, TaskCompletionSource<ApiVerificationRuleSet?> read)
    {
        ApiVerificationRuleSet? result;
        try
        {
            using var timeout = new CancellationTokenSource(ReadTimeout, _timeProvider);
            var rules = await _reader.ReadAsync(tenantId, _service, timeout.Token)
                .WaitAsync(ReadTimeout, _timeProvider)
                .ConfigureAwait(false);
            var set = new ApiVerificationRuleSet(rules, _service);

            lock (_gate)
            {
                entry.Copy = set;
                entry.CopyReadAt = startedAt;
                entry.RetryAt = null;
                entry.InFlight = null;
            }

            result = set;
        }
#pragma warning disable CA1031 // Any failure keeps the last good copy (spec 6.2); the type is logged, never the message.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            lock (_gate)
            {
                entry.RetryAt = _timeProvider.GetUtcNow() + RetryDelay;
                entry.InFlight = null;
                result = entry.Copy;
            }

            ApiVerificationLog.RulesReadFailed(_logger, tenantId, ex.GetType().Name, result is not null);
        }

        read.SetResult(result);
    }

    // Caller holds _gate.
    private Entry GetOrAddEntry(string tenantId)
    {
        if (_entries.TryGetValue(tenantId, out var node))
        {
            return node.Value;
        }

        while (_entries.Count >= _maxEnvironments && _order.First is { } oldest)
        {
            _entries.Remove(oldest.Value.TenantId);
            _order.RemoveFirst();
        }

        var entry = new Entry(tenantId);
        _entries[tenantId] = _order.AddLast(entry);
        return entry;
    }

    private sealed class Entry(string tenantId)
    {
        public string TenantId { get; } = tenantId;

        public ApiVerificationRuleSet? Copy { get; set; }

        public DateTimeOffset CopyReadAt { get; set; }

        public DateTimeOffset? RetryAt { get; set; }

        public Task<ApiVerificationRuleSet?>? InFlight { get; set; }
    }
}
