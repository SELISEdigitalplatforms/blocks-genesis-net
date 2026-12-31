using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blocks.Genesis;

/// <summary>
/// Registers and adds the captcha and MFA check for named APIs. Without <see cref="AddApiVerification{TCaptchaSecret}"/>
/// a service behaves exactly as before: no middleware, no rule read.
/// </summary>
public static class ApiVerificationExtensions
{
    internal const string LoggerCategory = "Blocks.Genesis.ApiVerification";

    /// <summary>
    /// Switches the check on for this service. Registers <typeparamref name="TCaptchaSecret"/> as the captcha secret
    /// source and the HTTP version of <see cref="IApiVerificationMfa"/> (blocks-iam at <c>BLOCKS_IAM_BASE_URL</c>), both
    /// scoped. A service's own <see cref="IApiVerificationMfa"/> wins, whether it is registered before or after this call.
    /// </summary>
    public static IServiceCollection AddApiVerification<TCaptchaSecret>(this IServiceCollection services)
        where TCaptchaSecret : class, IApiVerificationCaptchaSecret
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(new ApiVerificationRegistration(typeof(TCaptchaSecret)));
        services.AddScoped<IApiVerificationCaptchaSecret, TCaptchaSecret>();

        // TryAdd keeps a version registered earlier; one registered later is resolved anyway, because the last wins.
        services.TryAddScoped<IApiVerificationMfa, HttpApiVerificationMfa>();
        services.AddHttpContextAccessor();

        // Both outgoing calls follow no redirect and are never repeated.
        services.AddHttpClient(HttpApiVerificationMfa.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddHttpClient(ApiVerificationCaptcha.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler { AllowAutoRedirect = false });

        return services;
    }

    /// <summary>
    /// Adds the check when <see cref="AddApiVerification{TCaptchaSecret}"/> was called, and otherwise does nothing.
    /// <see cref="ApplicationConfigurations.ConfigureApiBranchMiddleware"/> already calls it, right after the member access
    /// check; call it yourself only in a pipeline built without that method, after authentication, authorization and
    /// every other access check.
    /// </summary>
    public static IApplicationBuilder UseApiVerification(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var services = app.ApplicationServices;
        if (services.GetService<ApiVerificationRegistration>() is null)
        {
            return app;
        }

        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory) ?? NullLogger.Instance;
        var timeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System;

        var rules = services.GetService<ApiVerificationRuleCache>() ?? new ApiVerificationRuleCache(
            services.GetService<IApiVerificationRuleReader>() ?? new MongoApiVerificationRuleReader(services.GetRequiredService<IDbContextProvider>()),
            services.GetRequiredService<IBlocksSecret>().ServiceName ?? string.Empty,
            timeProvider,
            logger);

        var captcha = services.GetService<ApiVerificationCaptcha>() ?? new ApiVerificationCaptcha(
            services.GetService<IApiVerificationCaptchaStore>() ?? new ApiVerificationCaptchaStore(
                services.GetRequiredService<IKeyValueStore>(),
                services.GetRequiredService<IDbContextProvider>()),
            services.GetRequiredService<IHttpClientFactory>(),
            timeProvider);

        ApiVerificationLog.Started(logger, rules.Service);
        return app.UseMiddleware<ApiVerificationMiddleware>(rules, captcha, timeProvider);
    }
}

/// <summary>Marks that <see cref="ApiVerificationExtensions.AddApiVerification{TCaptchaSecret}"/> was called.</summary>
internal sealed record ApiVerificationRegistration(Type CaptchaSecret);
