using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blocks.Genesis;

/// <summary>
/// What the member access check does with an environment session request it would refuse.
/// </summary>
public enum MemberAccessMode
{
    /// <summary>The check is not added: no middleware, no document read, no timer. The default.</summary>
    Off = 0,

    /// <summary>Decide and log one warning per request <see cref="Enforce"/> would refuse, never refuse.</summary>
    Audit = 1,

    /// <summary>Refuse with <c>403</c> (or <c>503</c> when the membership cannot be read).</summary>
    Enforce = 2,
}

/// <summary>
/// The member access check mode of this service, resolved once when the pipeline is built.
/// </summary>
/// <remarks>
/// Read from the <c>MemberAccessMode</c> environment variable (which includes values loaded from <c>.env</c>):
/// <c>Off</c>, <c>Audit</c> or <c>Enforce</c>, case ignored. A missing or blank value is <see cref="MemberAccessMode.Off"/>;
/// an unknown value is <see cref="MemberAccessMode.Off"/> too, with one warning. Unlike the root tenant guard the default is
/// <c>Off</c>, because the check needs the service's stored endpoint list first.
/// </remarks>
public sealed class MemberAccessSettings
{
    public const string EnvironmentSource = "environment";
    public const string DefaultSource = "default";

    public MemberAccessSettings(MemberAccessMode mode, string source)
    {
        Mode = mode;
        Source = source ?? throw new ArgumentNullException(nameof(source));
    }

    /// <summary>What the check does with a request it would refuse.</summary>
    public MemberAccessMode Mode { get; }

    /// <summary>Where the mode came from: <c>environment</c> or <c>default</c>.</summary>
    public string Source { get; }

    /// <summary>
    /// Resolves the mode from the environment, falling back to <see cref="MemberAccessMode.Off"/>, and logs it.
    /// </summary>
    public static MemberAccessSettings Resolve(ILogger? logger = null, Func<string, string?>? readEnvironment = null)
    {
        logger ??= NullLogger.Instance;
        readEnvironment ??= Environment.GetEnvironmentVariable;

        var settings = ResolveCore(readEnvironment(BlocksConstants.MemberAccessModeEnvironmentVariable), logger);
        MemberAccessLog.ModeResolved(logger, settings.Mode, settings.Source);
        return settings;
    }

    private static MemberAccessSettings ResolveCore(string? value, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return new MemberAccessSettings(MemberAccessMode.Off, DefaultSource);
        }

        var mode = ParseMode(value);
        if (mode is null)
        {
            // The variable's name only, never its value.
            MemberAccessLog.InvalidMode(logger, BlocksConstants.MemberAccessModeEnvironmentVariable);
            return new MemberAccessSettings(MemberAccessMode.Off, DefaultSource);
        }

        return new MemberAccessSettings(mode.Value, EnvironmentSource);
    }

    // Names only: Enum.TryParse would also take numbers such as "2".
    private static MemberAccessMode? ParseMode(string value) => value.Trim().ToUpperInvariant() switch
    {
        "OFF" => MemberAccessMode.Off,
        "AUDIT" => MemberAccessMode.Audit,
        "ENFORCE" => MemberAccessMode.Enforce,
        _ => null,
    };
}
