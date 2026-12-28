using Blocks.Genesis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;

namespace XUnitTest.RateLimit;

/// <summary>The rate limit as a call (<see cref="UserRateLimit"/>), against a fake limiter.</summary>
public class UserRateLimitTests
{
    private sealed class FakeLimiter(RateLimitDecision? decision) : IUserRateLimiter
    {
        public List<string> Keys { get; } = [];

        public Task<RateLimitDecision?> TryAcquireAsync(string key, CancellationToken cancellationToken = default)
        {
            Keys.Add(key);
            return Task.FromResult(decision);
        }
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

    private static ClaimsPrincipal User1 => RateLimitSubjectTests.Principal("u1", tenantId: "t1");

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

    private static void RequireSignIn(HttpContext context) =>
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new AuthorizeAttribute()), "test"));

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
    public async Task SignedInCaller_UsesTheMiddlewareKeyAndHeaders(string? userId, string? clientId, string type, string key)
    {
        var principal = RateLimitSubjectTests.Principal(userId, clientId, "t1");
        var called = new FakeLimiter(new RateLimitDecision(true, 19, 1));
        var direct = Context(called, principal);
        var viaMiddleware = new FakeLimiter(new RateLimitDecision(true, 19, 1));
        var piped = Context(viaMiddleware, principal);
        RequireSignIn(piped);

        Assert.True(await UserRateLimit.TryAcquireAsync(direct));
        await new UserRateLimitMiddleware(_ => Task.CompletedTask).InvokeAsync(piped);

        Assert.Equal(key, Assert.Single(called.Keys));
        Assert.Equal(viaMiddleware.Keys, called.Keys);
        Assert.Equal($"\"{type}\";q=20;w=1", direct.Response.Headers[UserRateLimitMiddleware.RateLimitPolicyHeader]);
        Assert.Equal($"\"{type}\";r=19;t=1", direct.Response.Headers[UserRateLimitMiddleware.RateLimitHeader]);
        Assert.Equal(piped.Response.Headers, direct.Response.Headers);
        Assert.False(direct.Response.Headers.ContainsKey("Retry-After"));
    }

    [Fact]
    public async Task Refused_SetsHeadersOnly_ThenWritesTheStandardRefusal()
    {
        var context = Context(new FakeLimiter(new RateLimitDecision(false, 0, 12)), User1);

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
        Assert.Contains("trace-1", Body(context));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task CalledTwice_CountsOnce_AndGivesTheSameAnswer(bool? allowed)
    {
        var limiter = new FakeLimiter(allowed is { } value ? new RateLimitDecision(value, 0, 1) : null);
        var context = Context(limiter, User1);

        var first = await UserRateLimit.TryAcquireAsync(context);
        var second = await UserRateLimit.TryAcquireAsync(context);

        Assert.Equal(allowed ?? true, first);
        Assert.Equal(first, second);
        Assert.Single(limiter.Keys);
    }

    [Fact]
    public async Task CalledOnAnEndpointTheMiddlewareCounts_CountsOnce()
    {
        var limiter = new FakeLimiter(new RateLimitDecision(true, 19, 1));
        var context = Context(limiter, User1);
        RequireSignIn(context);
        var allowedInEndpoint = false;

        await new UserRateLimitMiddleware(async c => allowedInEndpoint = await UserRateLimit.TryAcquireAsync(c)).InvokeAsync(context);

        Assert.True(allowedInEndpoint);
        Assert.Single(limiter.Keys);
    }

    [Fact]
    public async Task SeparateRequests_AreCountedSeparately()
    {
        var limiter = new FakeLimiter(new RateLimitDecision(true, 19, 1));

        await UserRateLimit.TryAcquireAsync(Context(limiter, User1));
        await UserRateLimit.TryAcquireAsync(Context(limiter, User1));

        Assert.Equal(2, limiter.Keys.Count);
    }

    [Fact]
    public async Task CallerWithoutAUserOrClient_IsAllowedAndNotCounted_UntilSignedIn()
    {
        var limiter = new FakeLimiter(new RateLimitDecision(false, 0, 30));
        var context = Context(limiter, Nobody);

        Assert.True(await UserRateLimit.TryAcquireAsync(context));
        AssertNoHeaders(context);
        Assert.Empty(limiter.Keys);

        context.User = User1;
        Assert.False(await UserRateLimit.TryAcquireAsync(context));
        Assert.Single(limiter.Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refused_Grpc_SendsRetryAfterOnce(bool supportsTrailers)
    {
        var context = Context(new FakeLimiter(new RateLimitDecision(false, 0, 12)), User1);
        context.Request.ContentType = "application/grpc";
        var trailers = new TrailersFeature();
        if (supportsTrailers)
        {
            context.Features.Set<IHttpResponseTrailersFeature>(trailers);
        }

        Assert.False(await UserRateLimit.TryAcquireAsync(context));
        await UserRateLimit.WriteRejectionAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        var source = supportsTrailers ? trailers.Trailers : context.Response.Headers;
        Assert.Equal("8", source["grpc-status"]);
        Assert.Equal("30", source["retry-after"]);
        Assert.Equal(!supportsTrailers, context.Response.Headers.ContainsKey("Retry-After"));
    }

    [Fact]
    public async Task MissingServices_AllowWithoutHeaders()
    {
        var limiter = new FakeLimiter(new RateLimitDecision(false, 0, 30));
        var noProvider = new DefaultHttpContext { User = User1 };
        Assert.Null(noProvider.RequestServices);

        foreach (var context in new[] { Context(null, User1), Context(limiter, User1, withSettings: false), noProvider })
        {
            Assert.True(await UserRateLimit.TryAcquireAsync(context));
            AssertNoHeaders(context);
        }

        Assert.Empty(limiter.Keys);
    }

    [Fact]
    public async Task UndecidedLimiter_AllowsWithoutHeaders()
    {
        var context = Context(new FakeLimiter(null), User1);

        Assert.True(await UserRateLimit.TryAcquireAsync(context));
        AssertNoHeaders(context);
    }

    [Fact]
    public async Task StartedResponse_StillDecides_WithoutTouchingHeaders()
    {
        var context = Context(new FakeLimiter(new RateLimitDecision(false, 0, 5)), User1);
        context.Features.Set<IHttpResponseFeature>(new StartedResponse());

        Assert.False(await UserRateLimit.TryAcquireAsync(context));
        AssertNoHeaders(context);
    }

    [Fact]
    public async Task Arguments_AreValidated()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => UserRateLimit.TryAcquireAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => UserRateLimit.WriteRejectionAsync(null!));
    }
}
