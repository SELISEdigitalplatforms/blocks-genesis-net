using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Blocks.Genesis;

/// <summary>
/// Registers and adds <see cref="RootTenantGuardMiddleware"/>.
/// </summary>
public static class RootTenantGuardExtensions
{
    internal const string LoggerCategory = "Blocks.Genesis.RootTenantGuard";

    /// <summary>
    /// Adds the root tenant guard. <see cref="ApplicationConfigurations.ConfigureApiBranchMiddleware"/> already adds it;
    /// call this only in a pipeline built without that method, after <c>UseAuthentication</c> and
    /// <c>UseAuthorization</c> and before the endpoints run.
    /// </summary>
    /// <remarks>
    /// The mode is resolved here, once: the registered <see cref="RootTenantGuardSettings"/>, or else the
    /// <c>RootTenantGuardMode</c> environment variable, defaulting to <see cref="RootTenantGuardMode.Audit"/>.
    /// </remarks>
    public static IApplicationBuilder UseRootTenantGuard(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var settings = app.ApplicationServices.GetService<RootTenantGuardSettings>()
            ?? RootTenantGuardSettings.Resolve(CreateLogger(app.ApplicationServices));

        return app.UseMiddleware<RootTenantGuardMiddleware>(settings);
    }

    /// <summary>
    /// Registers <see cref="RootTenantGuardSettings"/>. Called by <see cref="ApplicationConfigurations.ConfigureServices"/>.
    /// </summary>
    internal static IServiceCollection AddRootTenantGuard(
        this IServiceCollection services,
        Func<string, string?>? readEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(sp => RootTenantGuardSettings.Resolve(CreateLogger(sp), readEnvironment));
        return services;
    }

    private static ILogger? CreateLogger(IServiceProvider services) =>
        services.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory);
}
