using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Blocks.Genesis;

/// <summary>
/// The per-subject rate limit as a call, for endpoints <see cref="UserRateLimitMiddleware"/> does not count
/// because they have no authorization metadata and check the caller themselves.
/// </summary>
/// <remarks>
/// Call <see cref="TryAcquireAsync"/> after the caller is authenticated. A request is counted once, however often
/// this is called and also when the middleware already counted it.
/// </remarks>
public static class UserRateLimit
{
    private static readonly object AllowedItemKey = new();

    /// <summary>
    /// Counts this request against the caller in <see cref="HttpContext.User"/> (<c>user_id</c>, then
    /// <c>client_id</c>), with the same key, limit and cooldown as the middleware. A request without such a caller
    /// is allowed and not counted.
    /// </summary>
    /// <remarks>
    /// Sets <c>RateLimit-Policy</c> and <c>RateLimit</c> when a decision was made, and <c>Retry-After</c> when the
    /// request is refused. Never writes a status or a body. Fails open: when Redis cannot answer, or the limiter is
    /// not registered, the request is allowed without headers.
    /// </remarks>
    /// <returns>True when the request may run.</returns>
    /// <exception cref="OperationCanceledException">The client ended the request during the check.</exception>
    public static async Task<bool> TryAcquireAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Items.TryGetValue(AllowedItemKey, out var earlier) && earlier is bool allowedEarlier)
        {
            return allowedEarlier;
        }

        // Not remembered: the endpoint may authenticate the caller later and ask again.
        if (!RateLimitSubject.TryResolve(context.User, out var subject))
        {
            return true;
        }

        var limiter = context.RequestServices?.GetService<IUserRateLimiter>();
        var settings = context.RequestServices?.GetService<UserRateLimitSettings>();
        if (limiter is null || settings is null)
        {
            return true;
        }

        var outcome = await limiter
            .TryAcquireAsync(subject.BuildKey(settings.ServiceName), context.RequestAborted)
            .ConfigureAwait(false);

        // Null is fail open. It is remembered too: a check that timed out may still have been counted.
        context.Items[AllowedItemKey] = outcome?.Allowed ?? true;

        if (outcome is not { } decision)
        {
            return true;
        }

        if (!context.Response.HasStarted)
        {
            var headers = context.Response.Headers;
            headers[UserRateLimitMiddleware.RateLimitPolicyHeader] =
                UserRateLimitMiddleware.FormatPolicy(subject.Type, settings.PermitLimit, settings.WindowSeconds);
            headers[UserRateLimitMiddleware.RateLimitHeader] = UserRateLimitMiddleware.FormatRateLimit(
                subject.Type, decision.Allowed ? decision.Remaining : 0, decision.ResetSeconds);

            if (!decision.Allowed)
            {
                headers.RetryAfter = RetryAfter;
            }
        }

        return decision.Allowed;
    }

    /// <summary>
    /// Writes the standard refusal: 429 with a Problem Details body, or <c>RESOURCE_EXHAUSTED</c> for a gRPC call.
    /// Call it after <see cref="TryAcquireAsync"/> returned false, which sets the rate-limit headers.
    /// </summary>
    public static async Task WriteRejectionAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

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
                response.AppendTrailer("retry-after", RetryAfter);
            }
            else
            {
                // Trailers-only form: gRPC clients read the status from the headers.
                response.Headers["grpc-status"] = UserRateLimitMiddleware.GrpcResourceExhausted;
                response.Headers["grpc-message"] = UserRateLimitMiddleware.GrpcRejectionMessage;
                response.Headers["retry-after"] = RetryAfter;
            }

            return;
        }

        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.ContentType = "application/problem+json";
        response.Headers.RetryAfter = RetryAfter;

        var problem = new ProblemDetails
        {
            Type = "https://httpstatuses.com/429",
            Title = UserRateLimitMiddleware.RejectionTitle,
            Status = StatusCodes.Status429TooManyRequests,
            Detail = $"Rate limit exceeded. Retry after {RetryAfter} seconds.",
            Instance = context.TraceIdentifier
        };

        await response.WriteAsync(JsonSerializer.Serialize(problem), Encoding.UTF8, context.RequestAborted).ConfigureAwait(false);
    }

    private static string RetryAfter => BlocksConstants.RateLimitRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
}
