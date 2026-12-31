#pragma warning disable CA1707, CA2007 // same naming and await style as the other cache tests
using Blocks.Genesis;
using Blocks.Genesis.Entities.Os;
using MongoDB.Bson;
using XUnitTest.MemberAccessChecks;
using XUnitTest.TestDoubles;
using static XUnitTest.ApiVerificationChecks.FakeRuleReader;

namespace XUnitTest.ApiVerificationChecks;

/// <summary>The rules per environment: 30 seconds, shared reads, 2-second limit, retry after 5 seconds (spec 6.2, P3).</summary>
public class ApiVerificationRuleCacheTests
{
    private const string Env = "t-prod";

    private static (ApiVerificationRuleCache Cache, FakeRuleReader Reader, ManualClock Clock, RecordingLogger Logs) Create(int maxEnvironments = ApiVerificationRuleCache.MaxEnvironments)
    {
        var reader = new FakeRuleReader().Set(Env, Rule("os.a", captcha: true));
        var clock = new ManualClock();
        var logs = new RecordingLogger();
        return (new ApiVerificationRuleCache(reader, ApiVerificationKit.Service, clock, logs, maxEnvironments), reader, clock, logs);
    }

    // P3 and H11: a copy is used for 30 seconds from the start of its read; then the next call reads again.
    [Fact]
    public async Task Copy_UsedFor30Seconds_ThenReadAgain()
    {
        var (cache, reader, clock, _) = Create();

        Assert.NotNull((await cache.GetAsync(Env, CancellationToken.None))!.Find("os.a"));
        clock.Advance(TimeSpan.FromSeconds(29));
        reader.Set(Env);
        Assert.NotNull((await cache.GetAsync(Env, CancellationToken.None))!.Find("os.a"));
        Assert.Equal(1, reader.Reads);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null((await cache.GetAsync(Env, CancellationToken.None))!.Find("os.a"));
        Assert.Equal(2, reader.Reads);
    }

    // The 30 seconds count from the start of the read, not its end.
    [Fact]
    public async Task Lifetime_CountsFromReadStart()
    {
        var (cache, reader, clock, _) = Create();
        var gate = new TaskCompletionSource();
        reader.Gate = gate.Task;

        var first = cache.GetAsync(Env, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(1));
        gate.SetResult();
        await first;
        reader.Gate = null;

        clock.Advance(TimeSpan.FromSeconds(29));
        await cache.GetAsync(Env, CancellationToken.None);

        Assert.Equal(2, reader.Reads);
    }

    // C17: many calls without a fresh copy make one read; a caller who leaves does not cancel it.
    [Fact]
    public async Task ParallelCalls_ShareOneRead_CallerLeavingDoesNotCancel()
    {
        var (cache, reader, _, _) = Create();
        var gate = new TaskCompletionSource();
        reader.Gate = gate.Task;
        using var leaving = new CancellationTokenSource();

        var left = cache.GetAsync(Env, leaving.Token);
        var calls = Enumerable.Range(0, 50).Select(_ => cache.GetAsync(Env, CancellationToken.None)).ToList();
        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);
        gate.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, reader.Reads);
        Assert.All(results, r => Assert.NotNull(r!.Find("os.a")));
    }

    // A read over 2 seconds keeps the last good copy; without one the answer is null (503).
    [Fact]
    public async Task ReadOver2Seconds_NoCopy_Null()
    {
        var (cache, reader, clock, logs) = Create();
        reader.Gate = new TaskCompletionSource().Task;

        var call = cache.GetAsync(Env, CancellationToken.None);
        await ApiVerificationPipelineTestsAccess.WaitUntil(() => reader.Reads == 1);
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Null(await call);
        var line = Assert.Single(logs.WithId(8403));
        Assert.Contains("TenantId=t-prod", line.Message);
        Assert.Contains("UsesOlderCopy=False", line.Message);
    }

    // C10: a failed read keeps the older copy; the next try is only after 5 seconds.
    [Fact]
    public async Task FailedRead_KeepsOlderCopy_RetryAfter5Seconds()
    {
        var (cache, reader, clock, logs) = Create();
        await cache.GetAsync(Env, CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(30));
        reader.Failure = new TimeoutException("db");
        Assert.NotNull((await cache.GetAsync(Env, CancellationToken.None))!.Find("os.a"));
        Assert.Equal(2, reader.Reads);
        Assert.Contains("Exception=TimeoutException UsesOlderCopy=True", Assert.Single(logs.WithId(8403)).Message);

        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.NotNull(await cache.GetAsync(Env, CancellationToken.None));
        Assert.Equal(2, reader.Reads);

        clock.Advance(TimeSpan.FromSeconds(1));
        reader.Failure = null;
        reader.Set(Env);
        Assert.Null((await cache.GetAsync(Env, CancellationToken.None))!.Find("os.a"));
        Assert.Equal(3, reader.Reads);
    }

    // C10: without any copy every call is null until a read succeeds; the retry waits 5 seconds.
    [Fact]
    public async Task NoCopy_NullUntilARead_Succeeds()
    {
        var (cache, reader, clock, _) = Create();
        reader.Failure = new InvalidOperationException("down");

        Assert.Null(await cache.GetAsync(Env, CancellationToken.None));
        Assert.Null(await cache.GetAsync(Env, CancellationToken.None));
        Assert.Equal(1, reader.Reads);

        reader.Failure = null;
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.NotNull(await cache.GetAsync(Env, CancellationToken.None));
    }

    // A rule that cannot be parsed fails the read (the Mongo reader throws), so the older copy stays.
    [Fact]
    public async Task UnreadableRule_KeepsOlderCopy()
    {
        var (cache, reader, clock, _) = Create();
        await cache.GetAsync(Env, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(30));
        reader.Failure = new FormatException("RequireMfa is a string");

        Assert.NotNull((await cache.GetAsync(Env, CancellationToken.None))!.Find("os.a"));
    }

    // An environment without rules is a successful, empty read.
    [Fact]
    public async Task NoRules_IsAnEmptyCopy()
    {
        var (cache, reader, _, logs) = Create();
        reader.Set(Env);

        var set = await cache.GetAsync(Env, CancellationToken.None);

        Assert.NotNull(set);
        Assert.Equal(0, set!.Count);
        Assert.Empty(logs.WithId(8403));
    }

    // C15: another service's rule and another environment's rule do not apply; letter case does not matter.
    [Fact]
    public async Task OtherServiceAndEnvironment_NotApplied_LetterCaseIgnored()
    {
        var (cache, reader, _, _) = Create();
        reader.Set(Env, Rule("OS.Mixed.Case", mfa: true), Rule("os.other", captcha: true, service: "blocks-iam"), Rule("os.Neither"));
        reader.Set("t-second", Rule("os.second", captcha: true));

        var set = (await cache.GetAsync(Env, CancellationToken.None))!;

        Assert.NotNull(set.Find("  os.mixed.case "));
        Assert.Null(set.Find("os.other"));
        Assert.Null(set.Find("os.neither"));
        Assert.Null(set.Find("os.second"));
        Assert.Equal((Env, ApiVerificationKit.Service), Assert.Single(reader.Calls));
    }

    // Two rows with the same key: the first by ItemId decides.
    [Fact]
    public void DuplicateKey_FirstByItemIdDecides()
    {
        var set = new ApiVerificationRuleSet(
            [Rule("os.dup", captcha: true, itemId: "b"), Rule("os.dup", mfa: true, itemId: "a")], ApiVerificationKit.Service);

        Assert.True(set.Find("os.dup")!.RequireMfa);
    }

    // No tenant: the rules cannot be read.
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task NoTenant_Throws(string tenantId)
    {
        var (cache, reader, _, _) = Create();

        await Assert.ThrowsAnyAsync<ArgumentException>(() => cache.GetAsync(tenantId, CancellationToken.None));
        Assert.Equal(0, reader.Reads);
    }

    // At most this many environments are kept, the oldest dropped first.
    [Fact]
    public async Task EnvironmentLimit_DropsOldest()
    {
        var (cache, reader, _, _) = Create(maxEnvironments: 2);

        await cache.GetAsync("e1", CancellationToken.None);
        await cache.GetAsync("e2", CancellationToken.None);
        await cache.GetAsync("e3", CancellationToken.None);
        Assert.Equal(2, cache.CachedCount);

        await cache.GetAsync("e2", CancellationToken.None);
        Assert.Equal(3, reader.Reads);
        await cache.GetAsync("e1", CancellationToken.None);
        Assert.Equal(4, reader.Reads);
    }

    // The Mongo reader: the environment's own database, this service only, and a rule that cannot be parsed throws.
    [Fact]
    public async Task MongoReader_ReadsServiceRules_UnparseableThrows()
    {
        var database = new MongoDB.Driver.MongoClient("mongodb://127.0.0.1:27017").GetDatabase("av-rules-" + Guid.NewGuid().ToString("N"));
        try
        {
            var collection = database.GetCollection<BsonDocument>(ApiVerificationRule.CollectionName);
            await collection.InsertManyAsync(
            [
                new BsonDocument { { "_id", "1" }, { "ApiName", "os.a" }, { "ApiNameKey", "os.a" }, { "Service", "av-test" }, { "RequireCaptcha", true }, { "Unknown", 1 } },
                new BsonDocument { { "_id", "2" }, { "ApiName", "os.b" }, { "ApiNameKey", "os.b" }, { "Service", "blocks-iam" }, { "RequireMfa", "yes" } },
            ]);
            var provider = new Moq.Mock<IDbContextProvider>();
            provider.Setup(p => p.GetCollection<BsonDocument>("t-prod", ApiVerificationRule.CollectionName)).Returns(collection);
            var reader = new MongoApiVerificationRuleReader(provider.Object);

            var rules = await reader.ReadAsync("t-prod", "av-test", CancellationToken.None);
            var rule = Assert.Single(rules);
            Assert.True(rule.RequireCaptcha);
            Assert.False(rule.RequireMfa);

            await Assert.ThrowsAnyAsync<Exception>(() => reader.ReadAsync("t-prod", "blocks-iam", CancellationToken.None));
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }
}

internal static class ApiVerificationPipelineTestsAccess
{
    public static Task WaitUntil(Func<bool> condition) => XUnitTest.Middlewares.ApiVerificationPipelineTests.WaitUntil(condition);
}
