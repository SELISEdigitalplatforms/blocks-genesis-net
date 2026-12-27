using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Blocks.Genesis;

/// <summary>
/// Limit for callers with no user or client. All of them share one count per
/// <paramref name="TenantId"/> and <paramref name="Scope"/>.
/// </summary>
/// <param name="TenantId">Tenant the request is for, resolved by the caller.</param>
/// <param name="Scope">Name of the limited area, for example <c>gateway</c>.</param>
/// <param name="PermitLimit">Requests allowed per window. 0 or less means no limit.</param>
/// <param name="WindowSeconds">Window length in seconds.</param>
public sealed record AnonymousRateLimit(string TenantId, string Scope, int PermitLimit, int WindowSeconds = 60);

/// <summary>
/// The per-subject rate limit as a call, for endpoints <see cref="UserRateLimitMiddleware"/> does not count
/// because they have no authorization metadata and check the caller themselves.
/// </summary>
/// <remarks>
/// Call <see cref="TryAcquireAsync"/> once per request, after the caller is authenticated. An endpoint the
/// middleware already limits must not call it: the request would be counted twice.
/// </remarks>
public static class UserRateLimit
{
    private static readonly object RetryAfterItemKey = new();

    /// <summary>
    /// Counts this request against the caller in <see cref="HttpContext.User"/> (<c>user_id</c>, then
    /// <c>client_id</c>), with the same key, limit and cooldown as the middleware. Without such a caller it counts
    /// against <paramref name="anonymous"/> when given, and otherwise allows the request without counting it.
    /// </summary>
    /// <remarks>
    /// Sets <c>RateLimit-Policy</c> and <c>RateLimit</c> when a decision was made, and <c>Retry-After</c> when the
    /// request is refused. Never writes a status or a body. Fails open: when Redis cannot answer, or the limiter is
    /// not registered, the request is allowed without headers.
    /// </remarks>
    /// <returns>True when the request may run.</returns>
    /// <exception cref="OperationCanceledException">The client ended the request during the check.</exception>
    public static async Task<bool> TryAcquireAsync(HttpContext context, AnonymousRateLimit? anonymous = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        var isKnownCaller = RateLimitSubject.TryResolve(context.User, out var subject);
        if (!isKnownCaller)
        {
            if (anonymous is null || anonymous.PermitLimit <= 0)
            {
                return true;
            }

            subject = new RateLimitSubject(RateLimitSubject.AnonymousType, anonymous.Scope, anonymous.TenantId);
        }

        var limiter = context.RequestServices?.GetService<IUserRateLimiter>();
        var settings = context.RequestServices?.GetService<UserRateLimitSettings>();
        if (limiter is null || settings is null)
        {
            return true;
        }

        var key = subject.BuildKey(settings.ServiceName);
        var rule = isKnownCaller
            ? new RateLimitRule(settings.PermitLimit, settings.WindowSeconds, BlocksConstants.RateLimitRetryAfterSeconds)
            : new RateLimitRule(anonymous!.PermitLimit, anonymous.WindowSeconds, CooldownSeconds: 0);

        var outcome = isKnownCaller
            ? await limiter.TryAcquireAsync(key, context.RequestAborted).ConfigureAwait(false)
            : await limiter.TryAcquireAsync(key, rule, context.RequestAborted).ConfigureAwait(false);

        if (outcome is not { } decision)
        {
            // Fail open without headers: the limiter could not decide.
            return true;
        }

        var retryAfterSeconds = rule.CooldownSeconds > 0 ? rule.CooldownSeconds : Math.Max(1, decision.ResetSeconds);
        if (!decision.Allowed)
        {
            context.Items[RetryAfterItemKey] = retryAfterSeconds;
        }

        if (!context.Response.HasStarted)
        {
            var headers = context.Response.Headers;
            headers[UserRateLimitMiddleware.RateLimitPolicyHeader] =
                UserRateLimitMiddleware.FormatPolicy(subject.Type, rule.PermitLimit, rule.WindowSeconds);
            headers[UserRateLimitMiddleware.RateLimitHeader] = UserRateLimitMiddleware.FormatRateLimit(
                subject.Type, decision.Allowed ? decision.Remaining : 0, decision.ResetSeconds);

            if (!decision.Allowed)
            {
                headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            }
        }

        return decision.Allowed;
    }

    /// <summary>
    /// Writes the standard refusal: 429 with a Problem Details body, or <c>RESOURCE_EXHAUSTED</c> for a gRPC call.
    /// Call it after <see cref="TryAcquireAsync"/> returned false, which sets the rate-limit headers and the time to wait.
    /// </summary>
    public static async Task WriteRejectionAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var retryAfterSeconds = context.Items.TryGetValue(RetryAfterItemKey, out var stored) && stored is int seconds
            ? seconds
            : BlocksConstants.RateLimitRetryAfterSeconds;
        var retryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        var response = context.Response;

        if (UserRateLimitMiddleware.IsGrpcRequest(context.Request))
        {
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = UserRateLimitMiddleware.GrpcContentType;

            if (response.SupportsTrailers())
            {
                // gRPC clients read it from the trailers, so it is not also sent as a header.
                response.Headers.Remove("Retry-After");
                response.AppendTrailer("grpc-status", UserRateLimitMiddleware.GrpcResourceExhausted);
                response.AppendTrailer("grpc-message", UserRateLimitMiddleware.GrpcRejectionMessage);
                response.AppendTrailer("retry-after", retryAfter);
            }
            else
            {
                // Trailers-only form: gRPC clients read the status from the headers.
                response.Headers["grpc-status"] = UserRateLimitMiddleware.GrpcResourceExhausted;
                response.Headers["grpc-message"] = UserRateLimitMiddleware.GrpcRejectionMessage;
                response.Headers["retry-after"] = retryAfter;
            }

            return;
        }

        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.ContentType = "application/problem+json";
        response.Headers.RetryAfter = retryAfter;

        var problem = new ProblemDetails
        {
            Type = "https://httpstatuses.com/429",
            Title = UserRateLimitMiddleware.RejectionTitle,
            Status = StatusCodes.Status429TooManyRequests,
            Detail = string.Create(CultureInfo.InvariantCulture, $"Rate limit exceeded. Retry after {retryAfterSeconds} seconds."),
            Instance = context.TraceIdentifier
        };

        await response.WriteAsync(JsonSerializer.Serialize(problem), Encoding.UTF8, context.RequestAborted).ConfigureAwait(false);
    }
}
