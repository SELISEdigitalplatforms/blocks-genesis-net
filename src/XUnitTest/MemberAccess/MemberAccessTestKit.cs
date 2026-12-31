using Blocks.Genesis;
using Microsoft.Extensions.Logging;

namespace XUnitTest.MemberAccessChecks;

/// <summary>A log entry with its event id.</summary>
internal sealed record LogEntry(int EventId, LogLevel Level, string Message, Exception? Exception = null);

/// <summary>Captures every log line with its event id, from every category.</summary>
internal sealed class RecordingLogger : ILogger
{
    private readonly object _gate = new();
    private readonly List<LogEntry> _entries = [];

    public IReadOnlyList<LogEntry> Entries
    {
        get { lock (_gate) { return _entries.ToList(); } }
    }

    public IReadOnlyList<LogEntry> WithId(int eventId) => Entries.Where(e => e.EventId == eventId).ToList();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_gate)
        {
            _entries.Add(new LogEntry(eventId.Id, logLevel, formatter(state, exception), exception));
        }
    }

}

/// <summary>Hands every category the same <see cref="RecordingLogger"/>.</summary>
internal sealed class RecordingLoggerProvider(RecordingLogger logger) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => logger;

    public void Dispose()
    {
    }
}

/// <summary>
/// A row reader with programmable rows per person and environment. Counts reads, can fail, and can hold reads until
/// released so parallel callers overlap.
/// </summary>
internal sealed class FakeRowReader : IMemberRowReader
{
    private readonly object _gate = new();
    private readonly Dictionary<(string, string), List<MemberRow>> _rows = new();
    private int _reads;

    public int Reads => Volatile.Read(ref _reads);

    public Exception? Failure { get; set; }

    /// <summary>When set, every read waits for this task before answering.</summary>
    public Task? Gate { get; set; }

    public FakeRowReader Set(string tenantId, string userId, params MemberRow[] rows)
    {
        lock (_gate)
        {
            _rows[(tenantId, userId)] = rows.ToList();
        }

        return this;
    }

    public async Task<IReadOnlyList<MemberRow>> ReadAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reads);
        if (Gate is { } gate)
        {
            await gate.ConfigureAwait(false);
        }
        else
        {
            await Task.Yield();
        }

        if (Failure is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            return _rows.TryGetValue((tenantId, userId), out var rows) ? rows.ToList() : [];
        }
    }

    public static MemberRow Member(params string[] grants) => new(false, true, grants);

    public static MemberRow Owner(params string[] grants) => new(true, false, grants);

    public static MemberRow Invited(params string[] grants) => new(false, false, grants);
}

internal static class GuardDocuments
{
    /// <summary>The document of spec 6.2.</summary>
    public static ProjectFeatureGuards Example() => new()
    {
        Service = "example-service",
        Features =
        [
            new ProjectFeature
            {
                Id = "secrets",
                Label = "Secret",
                Group = "Secrets & Configs",
                Operations =
                [
                    new ProjectFeatureOperation { Id = "view", Label = "View secrets" },
                    new ProjectFeatureOperation { Id = "reveal", Label = "Reveal value", Warn = "Shows the secret in plain text" },
                ],
            },
        ],
        Endpoints = new Dictionary<string, IReadOnlyList<string>>
        {
            ["example::secret::gets"] = ["secrets::view"],
            ["example::secret::get-value"] = ["secrets::reveal"],
            ["POST /api/os/Webhooks/Save"] = ["webhooks::manage"],
            ["ANY /api/data/gateway"] = ["data-gateway::read-records", "data-gateway::change-records"],
            ["GET /api/iam/me"] = ["open"],
        },
    };

    public static ProjectFeatureGuards With(params (string Key, string[] Operations)[] endpoints) => new()
    {
        Service = "example-service",
        Endpoints = endpoints.ToDictionary(e => e.Key, e => (IReadOnlyList<string>)e.Operations),
    };
}
