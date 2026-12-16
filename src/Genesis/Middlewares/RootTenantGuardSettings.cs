using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blocks.Genesis;

/// <summary>
/// What <see cref="RootTenantGuardMiddleware"/> does with a request it would refuse.
/// </summary>
public enum RootTenantGuardMode
{
    /// <summary>Log one warning and let the request through. The default, so an unset value audits.</summary>
    Audit = 0,

    /// <summary>Refuse the request with <c>403</c>.</summary>
    Enforce = 1,

    /// <summary>Do nothing.</summary>
    Off = 2,
}

/// <summary>
/// The root tenant guard mode of this service, resolved once when the pipeline is built.
/// </summary>
/// <remarks>
/// Read from the <c>RootTenantGuardMode</c> environment variable (which includes values loaded from <c>.env</c>):
/// <c>Off</c>, <c>Audit</c> or <c>Enforce</c>, case ignored. A missing or unknown value is
/// <see cref="RootTenantGuardMode.Audit"/>.
/// </remarks>
public sealed class RootTenantGuardSettings
{
    public const string EnvironmentSource = "environment";
    public const string DefaultSource = "default";

    public RootTenantGuardSettings(RootTenantGuardMode mode, string source)
    {
        Mode = mode;
        Source = source ?? throw new ArgumentNullException(nameof(source));
    }

    /// <summary>What the guard does with a request it would refuse.</summary>
    public RootTenantGuardMode Mode { get; }

    /// <summary>Where the mode came from: <c>environment</c> or <c>default</c>.</summary>
    public string Source { get; }

    /// <summary>
    /// Resolves the mode from the environment, falling back to <see cref="RootTenantGuardMode.Audit"/>, and logs it.
    /// </summary>
    public static RootTenantGuardSettings Resolve(ILogger? logger = null, Func<string, string?>? readEnvironment = null)
    {
        logger ??= NullLogger.Instance;
        readEnvironment ??= Environment.GetEnvironmentVariable;

        var settings = ResolveCore(readEnvironment(BlocksConstants.RootTenantGuardModeEnvironmentVariable), logger);
        RootTenantGuardLog.ModeResolved(logger, settings.Mode, settings.Source);
        return settings;
    }

    private static RootTenantGuardSettings ResolveCore(string? value, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return new RootTenantGuardSettings(RootTenantGuardMode.Audit, DefaultSource);
        }

        var mode = ParseMode(value);
        if (mode is null)
        {
            RootTenantGuardLog.InvalidMode(logger, BlocksConstants.RootTenantGuardModeEnvironmentVariable);
            return new RootTenantGuardSettings(RootTenantGuardMode.Audit, DefaultSource);
        }

        return new RootTenantGuardSettings(mode.Value, EnvironmentSource);
    }

    // Names only: Enum.TryParse would also take numbers such as "1".
    private static RootTenantGuardMode? ParseMode(string value) => value.Trim().ToUpperInvariant() switch
    {
        "OFF" => RootTenantGuardMode.Off,
        "AUDIT" => RootTenantGuardMode.Audit,
        "ENFORCE" => RootTenantGuardMode.Enforce,
        _ => null,
    };
}
