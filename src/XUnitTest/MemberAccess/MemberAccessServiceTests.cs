#pragma warning disable CA1707, CA2007 // test naming and await style, as the tests next to this file
using Blocks.Genesis;
using XUnitTest.TestDoubles;
using static XUnitTest.MemberAccessChecks.FakeRowReader;

namespace XUnitTest.MemberAccessChecks;

/// <summary>Spec 5 and D4: the 30-second in-process cache of <see cref="MemberAccessService"/>.</summary>
public class MemberAccessServiceTests
{
    private readonly ManualClock _clock = new();

    [Fact]
    public async Task WarmRequest_ReadsNothing()
    {
        var reader = new FakeRowReader().Set("t-prod", "u1", Member("secrets::view"));
        var service = new MemberAccessService(reader, _clock);

        var first = await service.GetAsync("t-prod", "u1");
        var second = await service.GetAsync("t-prod", "u1");

        Assert.Same(first, second);
        Assert.Equal(1, reader.Reads);
    }

    // Example 11: a removed action is refused 30 seconds later at the latest.
    [Fact]
    public async Task CachedMember_IsReadAgainAfter30Seconds()
    {
        var reader = new FakeRowReader().Set("t-prod", "u1", Member("secrets::view", "secrets::reveal"));
        var service = new MemberAccessService(reader, _clock);
        await service.GetAsync("t-prod", "u1");

        reader.Set("t-prod", "u1", Member("secrets::view"));
        _clock.Advance(TimeSpan.FromSeconds(29));
        Assert.True((await service.GetAsync("t-prod", "u1")).Has("secrets::reveal"));

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False((await service.GetAsync("t-prod", "u1")).Has("secrets::reveal"));
        Assert.Equal(2, reader.Reads);
    }

    // C8: "no row" and "not accepted" are never cached, so a person who accepts is admitted on the next request.
    [Fact]
    public async Task NonMember_IsNeverCached()
    {
        var reader = new FakeRowReader().Set("t-prod", "u1", Invited("*"));
        var service = new MemberAccessService(reader, _clock);

        Assert.False((await service.GetAsync("t-prod", "u1")).IsMember);
        Assert.False((await service.GetAsync("t-prod", "nobody")).IsMember);
        reader.Set("t-prod", "u1", Member("secrets::view"));

        Assert.True((await service.GetAsync("t-prod", "u1")).IsMember);
        Assert.Equal(3, reader.Reads);
        Assert.Equal(1, service.CachedCount);
    }

    // H11: fresh reads the row now and caches the result.
    [Fact]
    public async Task Fresh_ReadsAgainAndRefreshesTheCache()
    {
        var reader = new FakeRowReader().Set("t-prod", "u1", Member("secrets::view"));
        var service = new MemberAccessService(reader, _clock);
        await service.GetAsync("t-prod", "u1");
        reader.Set("t-prod", "u1", Member("secrets::reveal"));

        var fresh = await service.GetAsync("t-prod", "u1", fresh: true);
        var cached = await service.GetAsync("t-prod", "u1");

        Assert.True(fresh.Has("secrets::reveal"));
        Assert.Same(fresh, cached);
        Assert.Equal(2, reader.Reads);
    }

    [Fact]
    public async Task Fresh_ThatFindsNoMemberDropsTheCachedAnswer()
    {
        var reader = new FakeRowReader().Set("t-prod", "u1", Member("secrets::view"));
        var service = new MemberAccessService(reader, _clock);
        await service.GetAsync("t-prod", "u1");
        reader.Set("t-prod", "u1");

        Assert.False((await service.GetAsync("t-prod", "u1", fresh: true)).IsMember);
        Assert.False((await service.GetAsync("t-prod", "u1")).IsMember);
        Assert.Equal(0, service.CachedCount);
    }

    // Example 10: 20 parallel requests of one person after a restart share one read.
    [Fact]
    public async Task ParallelColdRequests_ShareOneRead()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeRowReader { Gate = release.Task }.Set("t-prod", "u1", Member("secrets::view"));
        var service = new MemberAccessService(reader, _clock);

        var requests = Enumerable.Range(0, 20).Select(_ => Task.Run(() => service.GetAsync("t-prod", "u1"))).ToList();
        await Task.Delay(50);
        release.SetResult();
        var answers = await Task.WhenAll(requests);

        Assert.Equal(1, reader.Reads);
        Assert.All(answers, a => Assert.True(a.Has("secrets::view")));
    }

    // C6: a failed read throws to every waiter and caches nothing; the next request reads again.
    [Fact]
    public async Task FailedRead_ThrowsAndCachesNothing()
    {
        var reader = new FakeRowReader { Failure = new TimeoutException("db down") }.Set("t-prod", "u1", Member("secrets::view"));
        var service = new MemberAccessService(reader, _clock);

        await Assert.ThrowsAsync<TimeoutException>(() => service.GetAsync("t-prod", "u1"));
        Assert.Equal(0, service.CachedCount);

        reader.Failure = null;
        Assert.True((await service.GetAsync("t-prod", "u1")).IsMember);
        Assert.Equal(2, reader.Reads);
    }

    // C5: no user or no tenant is a non-member, without a read.
    [Theory]
    [InlineData("", "u1")]
    [InlineData("t-prod", "")]
    [InlineData(" ", " ")]
    public async Task BlankIds_AreNotMembersWithoutARead(string tenantId, string userId)
    {
        var reader = new FakeRowReader();
        var service = new MemberAccessService(reader, _clock);

        Assert.False((await service.GetAsync(tenantId, userId)).IsMember);
        Assert.Equal(0, reader.Reads);
    }

    // C14: when the cache is full, the oldest membership is dropped before another is added.
    [Fact]
    public async Task FullCache_DropsTheOldestFirst()
    {
        var reader = new FakeRowReader()
            .Set("t", "a", Member("x::y")).Set("t", "b", Member("x::y")).Set("t", "c", Member("x::y"));
        var service = new MemberAccessService(reader, _clock, maxEntries: 2);

        await service.GetAsync("t", "a");
        await service.GetAsync("t", "b");
        await service.GetAsync("t", "c");
        Assert.Equal(2, service.CachedCount);

        await service.GetAsync("t", "b");
        await service.GetAsync("t", "c");
        Assert.Equal(3, reader.Reads);
        await service.GetAsync("t", "a");
        Assert.Equal(4, reader.Reads);
    }

    [Fact]
    public void DefaultLimits_MatchTheSpec()
    {
        Assert.Equal(10_000, MemberAccessService.MaxCachedMemberships);
        Assert.Equal(TimeSpan.FromSeconds(30), MemberAccessService.CacheLifetime);
    }

    [Fact]
    public void Constructor_RejectsBadArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new MemberAccessService(null!, _clock));
        Assert.Throws<ArgumentNullException>(() => new MemberAccessService(new FakeRowReader(), null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MemberAccessService(new FakeRowReader(), _clock, 0));
    }

    [Fact]
    public async Task CancelledWaiter_DoesNotCancelTheSharedRead()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeRowReader { Gate = release.Task }.Set("t-prod", "u1", Member("secrets::view"));
        var service = new MemberAccessService(reader, _clock);
        using var cancel = new CancellationTokenSource();

        var cancelled = service.GetAsync("t-prod", "u1", cancellationToken: cancel.Token);
        var other = service.GetAsync("t-prod", "u1");
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        release.SetResult();

        Assert.True((await other).IsMember);
        Assert.Equal(1, reader.Reads);
    }
}
