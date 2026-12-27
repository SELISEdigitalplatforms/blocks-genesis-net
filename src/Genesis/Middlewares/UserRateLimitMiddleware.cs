using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

namespace Blocks.Genesis;

/// <summary>
/// Limits each authenticated subject (user, or OAuth client without a user) per service on
/// authorized and protected endpoints. Public endpoints, unauthenticated requests and principals
/// without <c>user_id</c> or <c>client_id</c> pass through without touching Redis.
/// </summary>
/// <remarks>
/// Registered by <see cref="ApplicationConfigurations.ConfigureApiBranchMiddleware"/> right after
/// <c>UseAuthorization()</c>. The counting and the refusal are <see cref="UserRateLimit"/>, which an endpoint
/// without authorization metadata can call itself. Rejections are written directly (no exception, no log entry).
/// </remarks>
public sealed class UserRateLimitMiddleware
{
    public const string RateLimitPolicyHeader = "RateLimit-Policy";
    public const string RateLimitHeader = "RateLimit";
    public const string RejectionTitle = "Rate Limit Exceeded";
    internal const string GrpcContentType = "application/grpc";
    internal const string GrpcResourceExhausted = "8";
    internal const string GrpcRejectionMessage = "Rate limit exceeded";

    private readonly RequestDelegate _next;

    public UserRateLimitMiddleware(RequestDelegate next)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (IsLimitedEndpoint(context.GetEndpoint()) &&
            !await UserRateLimit.TryAcquireAsync(context).ConfigureAwait(false))
        {
            await UserRateLimit.WriteRejectionAsync(context).ConfigureAwait(false);
            return;
        }

        await _next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Same public-endpoint rule as JWT parsing: limited only when the endpoint has authorization
    /// metadata and no <see cref="IAllowAnonymous"/>.
    /// </summary>
    internal static bool IsLimitedEndpoint(Endpoint? endpoint)
    {
        if (endpoint is null)
        {
            return false;
        }

        return endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null &&
               endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null;
    }

    internal static string FormatPolicy(string subjectType, int limit, int windowSeconds) =>
        string.Create(CultureInfo.InvariantCulture, $"\"{subjectType}\";q={limit};w={windowSeconds}");

    internal static string FormatRateLimit(string subjectType, int remaining, int resetSeconds) =>
        string.Create(CultureInfo.InvariantCulture, $"\"{subjectType}\";r={remaining};t={resetSeconds}");

    internal static bool IsGrpcRequest(HttpRequest request) =>
        request.ContentType?.StartsWith(GrpcContentType, StringComparison.OrdinalIgnoreCase) == true;
}
