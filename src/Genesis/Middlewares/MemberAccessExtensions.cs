using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Blocks.Genesis;

/// <summary>
/// Registers and adds the member access check (<see cref="IMemberAccess"/> and its middleware).
/// </summary>
public static class MemberAccessExtensions
{
    internal const string LoggerCategory = "Blocks.Genesis.MemberAccess";
    internal static readonly object HttpContextItemKey = new();

    /// <summary>
    /// What the member access check found for this request: the member's access from the check's single read, or null
    /// when the check does not apply to the request (mode <c>Off</c>, not an environment session, not covered, or the
    /// membership could not be read).
    /// </summary>
    public static MemberAccess? GetMemberAccess(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(HttpContextItemKey, out var value) ? value as MemberAccess : null;
    }

    /// <summary>
    /// Adds the member access check. <see cref="ApplicationConfigurations.ConfigureApiBranchMiddleware"/> already adds it,
    /// right after the root tenant guard; call this only in a pipeline built without that method, after
    /// <c>UseAuthentication</c>, <c>UseAuthorization</c> and <c>UseRootTenantGuard</c>.
    /// </summary>
    /// <remarks>
    /// The mode is resolved here, once: the registered <see cref="MemberAccessSettings"/>, or else the
    /// <c>MemberAccessMode</c> environment variable. With <see cref="MemberAccessMode.Off"/> (the default) nothing is added
    /// and nothing is read. Otherwise the service's endpoint list is read when the application has started.
    /// </remarks>
    public static IApplicationBuilder UseMemberAccess(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var services = app.ApplicationServices;
        var settings = services.GetService<MemberAccessSettings>() ?? MemberAccessSettings.Resolve(CreateLogger(services));
        if (settings.Mode == MemberAccessMode.Off)
        {
            return app;
        }

        var memberAccess = services.GetService<IMemberAccess>() ?? CreateMemberAccess(services);
        var list = services.GetService<FeatureGuardListLoader>() ?? CreateListLoader(services);

        IEnumerable<Endpoint> Endpoints() => services.GetService<EndpointDataSource>()?.Endpoints ?? [];
        var lifetime = services.GetService<IHostApplicationLifetime>();
        if (lifetime is null)
        {
            list.Start(Endpoints);
        }
        else
        {
            lifetime.ApplicationStarted.Register(() => list.Start(Endpoints));
        }

        return app.UseMiddleware<MemberAccessMiddleware>(memberAccess, list, settings);
    }

    /// <summary>
    /// Registers <see cref="MemberAccessSettings"/>, <see cref="IMemberAccess"/> and the endpoint list holder, whatever the
    /// mode. Nothing is read until used. Called by <see cref="ApplicationConfigurations.ConfigureServices"/>.
    /// </summary>
    internal static IServiceCollection AddMemberAccess(
        this IServiceCollection services,
        Func<string, string?>? readEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(sp => MemberAccessSettings.Resolve(CreateLogger(sp), readEnvironment));
        services.TryAddSingleton<IMemberAccess>(CreateMemberAccess);
        services.TryAddSingleton<FeatureGuardListLoader>(CreateListLoader);
        return services;
    }

    private static MemberAccessService CreateMemberAccess(IServiceProvider services) => new(
        new MongoMemberRowReader(services.GetRequiredService<IDbContextProvider>(), services.GetRequiredService<IBlocksSecret>()),
        services.GetService<TimeProvider>() ?? TimeProvider.System);

    private static FeatureGuardListLoader CreateListLoader(IServiceProvider services) => new(
        services.GetRequiredService<IKeyValueStore>(),
        services.GetRequiredService<IBlocksSecret>(),
        services.GetService<TimeProvider>() ?? TimeProvider.System,
        CreateLogger(services));

    private static ILogger? CreateLogger(IServiceProvider services) =>
        services.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory);
}
