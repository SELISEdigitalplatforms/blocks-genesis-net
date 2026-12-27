using Blocks.Genesis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using StackExchange.Redis;
using System.Security.Claims;
using System.Text.Json;

namespace XUnitTest.RateLimit;

/// <summary>The rate limit as a call (<see cref="UserRateLimit"/>), against a fake limiter.</summary>
public class UserRateLimitTests
{
    private static readonly AnonymousRateLimit Gateway = new("t1", "gateway", 100);

    private sealed class FakeLimiter(RateLimitDecision? decision) : IUserRateLimiter
    {
        public List<(string Key, RateLimitRule? Rule)> Calls { get; } = [];

        public Task<RateLimitDecision?> TryAcquireAsync(string key, CancellationToken cancellationToken = default)
        {
            Calls.Add((key, null));
            return Task.FromResult(decision);
        }

        public Task<RateLimitDecision?> TryAcquireAsync(string key, RateLimitRule rule, CancellationToken cancellationToken = default)
        {
            Calls.Add((key, rule));
            return Task.FromResult(decision);
        }
    }

    /// <summary>An implementer written before rules existed.</summary>
    private sealed class KeyOnlyLimiter : IUserRateLimiter
    {
        public Task<RateLimitDecision?> TryAcquireAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<RateLimitDecision?>(new RateLimitDecision(false, 0, 30));
    }

    private sealed class TrailersFeature : IHttpResponseTrailersFeature
    {
        public IHeaderDictionary Trailers { get; set; } = new HeaderDictionary();
    }

    private sealed class StartedResponse : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private static ClaimsPrincipal Nobody => new(new ClaimsIdentity());

    private static DefaultHttpContext Context(IUserRateLimiter? limiter, ClaimsPrincipal user, bool withSettings = true)
    {
        var services = new ServiceCollection();
        if (limiter is not null)
        {
            services.AddSingleton(limiter);
        }

        if (withSettings)
        {
            services.AddSingleton(new UserRateLimitSettings(20, UserRateLimitSettings.EnvironmentSource, "svc-a"));
        }

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider(), User = user, TraceIdentifier = "trace-1" };
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static void AssertNoHeaders(HttpContext context)
    {
        Assert.False(context.Response.Headers.ContainsKey(UserRateLimitMiddleware.RateLimitHeader));
        Assert.False(context.Response.Headers.ContainsKey(UserRateLimitMiddleware.RateLimitPolicyHeader));
        Assert.False(context.Response.Headers.ContainsKey("Retry-After"));
    }

    private static string Body(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return new StreamReader(context.Response.Body).ReadToEnd();
    }

    [Theory]
    [InlineData("u1", null, "user", "ratelimit:svc-a:t1:user:u1")]
    [InlineData("u1", "c1", "user", "ratelimit:svc-a:t1:user:u1")]
    [InlineData(null, "c1", "client", "ratelimit:svc-a:t1:client:c1")]
    public async Task SignedInCaller_UsesTheMiddlewareKeyAndHeaders_EvenWhenAnonymousIsGiven(string? userId, string? clientId, string type, string key)
    {
        var principal = RateLimitSubjectTests.Principal(userId, clientId, "t1");
        var called = new FakeLimiter(new RateLimitDecision(true, 19, 1));
        var direct = Context(called, principal);
        var viaMiddleware = new FakeLimiter(new RateLimitDecision(true, 19, 1));
        var piped = Context(viaMiddleware, principal);
        piped.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new AuthorizeAttribute()), "test"));

        Assert.True(await UserRateLimit.TryAcquireAsync(direct, Gateway));
        await new UserRateLimitMiddleware(_ => Task.CompletedTask).InvokeAsync(piped);

        Assert.Equal((key, null), Assert.Single(called.Calls));
        Assert.Equal(viaMiddleware.Calls, called.Calls);
        Assert.Equal($"\"{type}\";q=20;w=1", direct.Response.Headers[UserRateLimitMiddleware.RateLimitPolicyHeader]);
        Assert.Equal($"\"{type}\";r=19;t=1", direct.Response.Headers[UserRateLimitMiddleware.RateLimitHeader]);
        Assert.Equal(piped.Response.Headers, direct.Response.Headers);
        Assert.False(direct.Response.Headers.ContainsKey("Retry-After"));
    }

    [Fact]
    public async Task SignedInCaller_Refused_SetsHeadersOnly_ThenWritesTheStandardRefusal()
    {
        var context = Context(new FakeLimiter(new RateLimitDecision(false, 0, 12)), RateLimitSubjectTests.Principal("u1", tenantId: "t1"));

        Assert.False(await UserRateLimit.TryAcquireAsync(context));

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(string.Empty, Body(context));
        Assert.Equal("\"user\";r=0;t=12", context.Response.Headers[UserRateLimitMiddleware.RateLimitHeader]);
        Assert.Equal("30", context.Response.Headers.RetryAfter);

        await UserRateLimit.WriteRejectionAsync(context);

        Assert.Equal(429, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
        Assert.Equal("30", context.Response.Headers.RetryAfter);
        Assert.Contains("Retry after 30 seconds.", Body(context));
    }

    [Fact]
    public async Task Anonymous_Allowed_CountsPerTenantAndScope_WithNoCooldown()
    {
        var limiter = new FakeLimiter(new RateLimitDecision(true, 99, 42));
        var context = Context(limiter, Nobody);

        Assert.True(await UserRateLimit.TryAcquireAsync(context, Gateway));

        Assert.Equal(("ratelimit:svc-a:t1:anonymous:gateway", new RateLimitRule(100, 60, 0)), Assert.Single(limiter.Calls));
        Assert.Equal("\"anonymous\";q=100;w=60", context.Response.Headers[UserRateLimitMiddleware.RateLimitPolicyHeader]);
        Assert.Equal("\"anonymous\";r=99;t=42", context.Response.Headers[UserRateLimitMiddleware.RateLimitHeader]);
        Assert.False(context.Response.Headers.ContainsKey("Retry-After"));
    }

    [Theory]
    [InlineData(42, "42")]
    [InlineData(0, "1")]
    public async Task Anonymous_Refused_RetryAfterIsTheTimeToTheWindowEnd(int resetSeconds, string retryAfter)
    {
        var context = Context(new FakeLimiter(new RateLimitDecision(false, 0, resetSeconds)), Nobody);

        Assert.False(await UserRateLimit.TryAcquireAsync(context, Gateway));
        Assert.Equal(retryAfter, context.Response.Headers.RetryAfter);

        await UserRateLimit.WriteRejectionAsync(context);

        Assert.Equal(429, context.Response.StatusCode);
        Assert.Equal(retryAfter, context.Response.Headers.RetryAfter);
        using var body = JsonDocument.Parse(Body(context));
        Assert.Equal($"Rate limit exceeded. Retry after {retryAfter} seconds.", body.RootElement.GetProperty("detail").GetString());
        Assert.Equal("trace-1", body.RootElement.GetProperty("instance").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refused_Grpc_SendsRetryAfterOnce(bool supportsTrailers)
    {
        var context = Context(new FakeLimiter(new RateLimitDecision(false, 0, 42)), Nobody);
        context.Request.ContentType = "application/grpc";
        var trailers = new TrailersFeature();
        if (supportsTrailers)
        {
            context.Features.Set<IHttpResponseTrailersFeature>(trailers);
        }

        Assert.False(await UserRateLimit.TryAcquireAsync(context, Gateway));
        await UserRateLimit.WriteRejectionAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        var source = supportsTrailers ? trailers.Trailers : context.Response.Headers;
        Assert.Equal("8", source["grpc-status"]);
        Assert.Equal("42", source["retry-after"]);
        Assert.Equal(!supportsTrailers, context.Response.Headers.ContainsKey("Retry-After"));
    }

    [Fact]
    public async Task Anonymous_WithoutALimit_IsAllowedAndNotCounted()
    {
        var limiter = new FakeLimiter(new RateLimitDecision(false, 0, 30));

        foreach (var anonymous in new[] { null, Gateway with { PermitLimit = 0 }, Gateway with { PermitLimit = -1 } })
        {
            var context = Context(limiter, Nobody);
            Assert.True(await UserRateLimit.TryAcquireAsync(context, anonymous));
            AssertNoHeaders(context);
        }

        Assert.Empty(limiter.Calls);
    }

    [Fact]
    public async Task Anonymous_IgnoresAddressAndIdentityHeaders()
    {
        var limiter = new FakeLimiter(new RateLimitDecision(true, 5, 1));
        var context = Context(limiter, Nobody);
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.0.0.8");
        context.Request.Headers["X-Forwarded-For"] = "10.0.0.9";
        context.Request.Headers["X-User-Id"] = "u2";

        await UserRateLimit.TryAcquireAsync(context, Gateway);

        Assert.Equal("ratelimit:svc-a:t1:anonymous:gateway", Assert.Single(limiter.Calls).Key);
    }

    [Fact]
    public async Task MissingServices_AllowWithoutHeaders()
    {
        var limiter = new FakeLimiter(new RateLimitDecision(false, 0, 30));
        var noProvider = new DefaultHttpContext { User = Nobody };
        Assert.Null(noProvider.RequestServices);

        foreach (var context in new[] { Context(null, Nobody), Context(limiter, Nobody, withSettings: false), noProvider })
        {
            Assert.True(await UserRateLimit.TryAcquireAsync(context, Gateway));
            AssertNoHeaders(context);
            context.User = RateLimitSubjectTests.Principal("u1");
            Assert.True(await UserRateLimit.TryAcquireAsync(context));
            AssertNoHeaders(context);
        }

        Assert.Empty(limiter.Calls);
    }

    [Fact]
    public async Task RedisFailure_AllowsWithoutHeaders()
    {
        var database = new Mock<IDatabase>();
        database
            .Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "down"));
        var cache = new Mock<ICacheClient>();
        cache.Setup(c => c.CacheDatabase()).Returns(database.Object);
        var limiter = new RedisSlidingWindowRateLimiter(cache.Object, new UserRateLimitSettings(20, UserRateLimitSettings.EnvironmentSource, "svc-a"));

        foreach (var user in new[] { Nobody, RateLimitSubjectTests.Principal("u1") })
        {
            var context = Context(limiter, user);
            Assert.True(await UserRateLimit.TryAcquireAsync(context, Gateway));
            AssertNoHeaders(context);
        }

        Assert.Equal(2, database.Invocations.Count);
    }

    [Fact]
    public async Task LimiterWithoutRuleSupport_IsUndecidedForRules_AndAnonymousIsAllowed()
    {
        IUserRateLimiter limiter = new KeyOnlyLimiter();
        Assert.Null(await limiter.TryAcquireAsync("k", new RateLimitRule(1, 60, 0)));

        var context = Context(limiter, Nobody);
        Assert.True(await UserRateLimit.TryAcquireAsync(context, Gateway));
        AssertNoHeaders(context);

        Assert.False(await UserRateLimit.TryAcquireAsync(Context(limiter, RateLimitSubjectTests.Principal("u1")), Gateway));
    }

    [Fact]
    public async Task StartedResponse_StillDecides_WithoutTouchingHeaders()
    {
        var context = Context(new FakeLimiter(new RateLimitDecision(false, 0, 5)), Nobody);
        context.Features.Set<IHttpResponseFeature>(new StartedResponse());

        Assert.False(await UserRateLimit.TryAcquireAsync(context, Gateway));
        AssertNoHeaders(context);
    }

    [Fact]
    public async Task Middleware_DoesNotCountAnonymousCallers()
    {
        var limiter = new FakeLimiter(new RateLimitDecision(false, 0, 30));
        var context = Context(limiter, Nobody);
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new AuthorizeAttribute()), "test"));
        var ran = false;

        await new UserRateLimitMiddleware(_ => { ran = true; return Task.CompletedTask; }).InvokeAsync(context);

        Assert.True(ran);
        Assert.Empty(limiter.Calls);
        AssertNoHeaders(context);
    }

    [Fact]
    public async Task Rejection_WithoutAPriorCheck_UsesTheDefaultRetryAfter()
    {
        var context = Context(null, Nobody);

        await UserRateLimit.WriteRejectionAsync(context);

        Assert.Equal(429, context.Response.StatusCode);
        Assert.Equal("30", context.Response.Headers.RetryAfter);
    }

    [Fact]
    public async Task Arguments_AreValidated()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => UserRateLimit.TryAcquireAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => UserRateLimit.WriteRejectionAsync(null!));

        var limiter = new RedisSlidingWindowRateLimiter(new Mock<ICacheClient>().Object, new UserRateLimitSettings(20, UserRateLimitSettings.EnvironmentSource, "svc-a"));
        foreach (var rule in new[] { new RateLimitRule(0, 60, 0), new RateLimitRule(1, 0, 0), new RateLimitRule(1, 60, -1) })
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => limiter.TryAcquireAsync("k", rule));
        }
    }
}
