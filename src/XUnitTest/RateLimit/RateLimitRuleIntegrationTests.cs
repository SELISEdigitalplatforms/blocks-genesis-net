using Blocks.Genesis;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace XUnitTest.RateLimit;

/// <summary>Rules without a cooldown, and the anonymous limit, against a real Redis.</summary>
public class RateLimitRuleIntegrationTests
{
    private static string NewService() => $"svc-rule-{Guid.NewGuid():N}";

    private static RedisSlidingWindowRateLimiter Limiter(string service) => new(
        RedisTestServer.CountingClient().Client,
        new UserRateLimitSettings(20, UserRateLimitSettings.EnvironmentSource, service),
        null,
        RedisTestServer.Relaxed);

    /// <summary>Waits until at least <paramref name="seconds"/> are left in the current window of that length.</summary>
    private static async Task WaitForRoomInWindowAsync(int windowSeconds, double seconds)
    {
        while (await SecondsLeftAsync(windowSeconds) < seconds)
        {
            await Task.Delay(20);
        }
    }

    private static async Task<double> SecondsLeftAsync(int windowSeconds)
    {
        var time = (StackExchange.Redis.RedisResult[])(await RedisTestServer.Database.ExecuteAsync("TIME"))!;
        var nowMs = (long)time[0] * 1000 + (long)time[1] / 1000;
        return windowSeconds - nowMs % (windowSeconds * 1000L) / 1000.0;
    }

    [Fact]
    public async Task NoCooldown_RefusesUntilTheWindowEnds_ThenGivesTheFullLimitAgain()
    {
        var service = NewService();
        var key = $"ratelimit:{service}:t1:anonymous:gateway";
        var limiter = Limiter(service);
        var rule = new RateLimitRule(5, 3, 0);
        await limiter.TryAcquireAsync($"ratelimit:{service}:warmup", rule);
        await WaitForRoomInWindowAsync(3, 2.5);

        for (var i = 0; i < 5; i++)
        {
            var allowed = (await limiter.TryAcquireAsync(key, rule))!.Value;
            Assert.True(allowed.Allowed);
            Assert.Equal(4 - i, allowed.Remaining);
        }

        var refused = default(RateLimitDecision);
        for (var i = 0; i < 20; i++)
        {
            refused = (await limiter.TryAcquireAsync(key, rule))!.Value;
            Assert.False(refused.Allowed);
            Assert.InRange(refused.ResetSeconds, 1, 3);
        }

        Assert.False(await RedisTestServer.Database.HashExistsAsync(key, "cu"));
        Assert.Equal(5, (long)await RedisTestServer.Database.HashGetAsync(key, "cc"));

        // A caller that waits exactly as long as it was told gets the whole limit.
        await Task.Delay(TimeSpan.FromSeconds(refused.ResetSeconds));
        await WaitForRoomInWindowAsync(3, 0.5);
        for (var i = 0; i < 5; i++)
        {
            Assert.True((await limiter.TryAcquireAsync(key, rule))!.Value.Allowed);
        }

        await RedisTestServer.FlushAsync($"ratelimit:{service}:*");
    }

    [Fact]
    public async Task SixtySecondWindow_KeyOutlivesTheWindow_AndResetIsTheWindowEnd()
    {
        var service = NewService();
        var key = $"ratelimit:{service}:t1:anonymous:gateway";
        var limiter = Limiter(service);
        var rule = new RateLimitRule(2, 60, 0);
        await limiter.TryAcquireAsync($"ratelimit:{service}:warmup", rule);
        await WaitForRoomInWindowAsync(60, 3);

        await limiter.TryAcquireAsync(key, rule);
        await limiter.TryAcquireAsync(key, rule);
        var refused = (await limiter.TryAcquireAsync(key, rule))!.Value;
        var left = await SecondsLeftAsync(60);

        Assert.False(refused.Allowed);
        Assert.InRange(refused.ResetSeconds, left - 0.01, left + 2);
        var ttl = (await RedisTestServer.Database.KeyTimeToLiveAsync(key))!.Value.TotalSeconds;
        Assert.InRange(ttl, 60, 121);
        await RedisTestServer.FlushAsync($"ratelimit:{service}:*");
    }

    [Fact]
    public async Task RuleWithCooldown_BlocksForTheCooldown()
    {
        var service = NewService();
        var key = $"ratelimit:{service}:t1:user:u1";
        var limiter = Limiter(service);
        var rule = new RateLimitRule(1, 60, 7);
        await WaitForRoomInWindowAsync(60, 2);

        Assert.True((await limiter.TryAcquireAsync(key, rule))!.Value.Allowed);
        Assert.Equal(new RateLimitDecision(false, 0, 7), await limiter.TryAcquireAsync(key, rule));
        Assert.True(await RedisTestServer.Database.HashExistsAsync(key, "cu"));
        await RedisTestServer.FlushAsync($"ratelimit:{service}:*");
    }

    [Fact]
    public async Task AnonymousCallers_ShareOneCountPerTenant_ApartFromUsers()
    {
        var service = NewService();
        var services = new ServiceCollection()
            .AddSingleton<IUserRateLimiter>(Limiter(service))
            .AddSingleton(new UserRateLimitSettings(20, UserRateLimitSettings.EnvironmentSource, service))
            .BuildServiceProvider();
        await WaitForRoomInWindowAsync(60, 3);

        async Task<bool> Call(string tenant, string? userId = null)
        {
            var context = new DefaultHttpContext { RequestServices = services };
            if (userId is not null)
            {
                context.User = RateLimitSubjectTests.Principal(userId, tenantId: tenant);
            }

            return await UserRateLimit.TryAcquireAsync(context, new AnonymousRateLimit(tenant, "gateway", 2));
        }

        Assert.True(await Call("t1"));
        Assert.True(await Call("t1"));
        Assert.False(await Call("t1"));
        Assert.True(await Call("t2"));
        Assert.True(await Call("t1", "u1"));
        Assert.True(await RedisTestServer.Database.KeyExistsAsync($"ratelimit:{service}:t1:user:u1"));
        await RedisTestServer.FlushAsync($"ratelimit:{service}:*");
    }
}
