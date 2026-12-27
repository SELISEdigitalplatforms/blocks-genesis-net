using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Blocks.Genesis;

/// <summary>
/// Keeps the root tenant's own data to members of the root project, for every endpoint of the service.
/// </summary>
/// <remarks>
/// <para>
/// Why: every console user signs in to the root tenant, and that sign-in holds every root permission (an impersonated
/// token's permissions are checked in the root tenant, so a project member's role has to find them there). A plain
/// console token therefore passes <see cref="ProtectedEndPointAttribute"/> on the root tenant's own data.
/// </para>
/// <para>
/// The rule is decided on the token's tenant (<see cref="BlocksContext.TenantId"/>, the tenant a request reads and
/// writes), and the root tenant is the one flagged <see cref="Tenant.IsRootTenant"/>:
/// <list type="bullet">
///   <item>not the root tenant: the request is not touched;</item>
///   <item>the root tenant: only an impersonation into root whose request tenant
///   (<see cref="BlocksContext.OriginalTenantId"/>) is the root tenant too gets in. A plain console token, a machine
///   (client credentials) token of the root tenant, and a root token sent with another tenant's key are refused.</item>
/// </list>
/// A tenant lookup that throws or finds no tenant counts as a refusal (fail closed): a signed-in token always belongs
/// to a tenant that exists, and <see cref="ITenants.GetTenantByID"/> answers <c>null</c>, not an error, when its
/// database cannot be read and the tenant is not cached. Endpoints without a route match, endpoints that allow anonymous
/// callers, unauthenticated requests and endpoints marked <see cref="RootConsoleApiAttribute"/> are skipped.
/// </para>
/// <para>
/// One exception, for an endpoint marked <see cref="EnvironmentExitApiAttribute"/>: an impersonation whose environment
/// is not found goes on when the request's tenant is found and is the root tenant. The environment was deleted while the
/// person was inside, and they must still be able to leave it.
/// </para>
/// <para>
/// <see cref="RootTenantGuardSettings.Mode"/> decides what a refusal does: <see cref="RootTenantGuardMode.Audit"/>
/// (the default) logs one warning and lets the request through, <see cref="RootTenantGuardMode.Enforce"/> answers
/// <c>403</c>, and <see cref="RootTenantGuardMode.Off"/> does nothing.
/// </para>
/// </remarks>
public class RootTenantGuardMiddleware
{
    internal const string RefusalMessage = "Forbidden: Root_Tenant_Token_Not_Allowed";
    internal const string AuditedOutcome = "Audited";
    internal const string RefusedOutcome = "Refused";

    private const string NoValue = "-";

    private readonly RequestDelegate _next;
    private readonly ITenants _tenants;
    private readonly ILogger<RootTenantGuardMiddleware> _logger;
    private readonly RootTenantGuardMode _mode;

    public RootTenantGuardMiddleware(
        RequestDelegate next,
        ITenants tenants,
        ILogger<RootTenantGuardMiddleware> logger,
        RootTenantGuardSettings settings)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _tenants = tenants ?? throw new ArgumentNullException(nameof(tenants));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(settings);
        _mode = settings.Mode;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var endpoint = context.GetEndpoint();
        if (_mode == RootTenantGuardMode.Off || endpoint is null || IsSkipped(endpoint))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // The same context the data layer reads, so the guard decides on the tenant the request acts on.
        BlocksHttpContextAccessor.EnsureInitialized(context);
        var blocksContext = BlocksContext.GetContext();
        if (blocksContext is not { IsAuthenticated: true }
            || FindViolation(blocksContext) is not { } violation
            || IsExitFromMissingEnvironment(endpoint, blocksContext, violation))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var refuse = _mode == RootTenantGuardMode.Enforce;
        LogViolation(context, endpoint, blocksContext, violation, refuse);

        if (refuse)
        {
            await TenantContextHelper.RejectRequest(context, StatusCodes.Status403Forbidden, RefusalMessage).ConfigureAwait(false);
            return;
        }

        await _next(context).ConfigureAwait(false);
    }

    private static bool IsSkipped(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null ||
        endpoint.Metadata.GetMetadata<RootConsoleApiAttribute>() is not null;

    // The token's tenant was not found. That fails closed because it could be the root tenant while the database is down.
    // Here it cannot be: the root tenant itself is found, and it is not the token's tenant.
    private bool IsExitFromMissingEnvironment(Endpoint endpoint, BlocksContext blocksContext, RootTenantGuardViolation violation) =>
        violation == RootTenantGuardViolation.TenantNotFound &&
        blocksContext.Impersonated &&
        endpoint.Metadata.GetMetadata<EnvironmentExitApiAttribute>() is not null &&
        !string.Equals(blocksContext.OriginalTenantId, blocksContext.TenantId, StringComparison.Ordinal) &&
        LookUp(blocksContext.OriginalTenantId) == TenantKind.Root;

    /// <summary>Null when the request may go on; otherwise why it would be refused.</summary>
    internal RootTenantGuardViolation? FindViolation(BlocksContext blocksContext)
    {
        switch (LookUp(blocksContext.TenantId))
        {
            case TenantKind.NotRoot:
                return null;
            case TenantKind.NotFound:
                return RootTenantGuardViolation.TenantNotFound;
            case TenantKind.LookupFailed:
                return RootTenantGuardViolation.TenantLookupFailed;
        }

        return blocksContext.Impersonated
            ? CheckRequestTenant(blocksContext)
            : PlainTokenViolation(blocksContext);
    }

    // The token is an impersonation into root: allowed only when the request's tenant is root too.
    private RootTenantGuardViolation? CheckRequestTenant(BlocksContext blocksContext)
    {
        if (string.Equals(blocksContext.OriginalTenantId, blocksContext.TenantId, StringComparison.Ordinal))
        {
            return null;
        }

        return LookUp(blocksContext.OriginalTenantId) switch
        {
            TenantKind.Root => null,
            TenantKind.NotFound => RootTenantGuardViolation.TenantNotFound,
            TenantKind.LookupFailed => RootTenantGuardViolation.TenantLookupFailed,
            _ => RootTenantGuardViolation.RequestTenantNotRoot,
        };
    }

    private static RootTenantGuardViolation PlainTokenViolation(BlocksContext blocksContext) =>
        string.IsNullOrEmpty(blocksContext.OriginalTenantId) ||
        string.Equals(blocksContext.OriginalTenantId, blocksContext.TenantId, StringComparison.Ordinal)
            ? RootTenantGuardViolation.PlainRootToken
            : RootTenantGuardViolation.CrossTenantRootToken;

    private TenantKind LookUp(string? tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return TenantKind.NotRoot;
        }

        try
        {
            return _tenants.GetTenantByID(tenantId) switch
            {
                // No tenant: the database could not be read and nothing was cached, or the tenant is disabled or gone.
                // Either way the root tenant cannot be ruled out, so it fails closed like a lookup that throws.
                null => TenantKind.NotFound,
                { IsRootTenant: true } => TenantKind.Root,
                _ => TenantKind.NotRoot,
            };
        }
#pragma warning disable CA1031 // Fail closed: whatever the lookup throws, the tenant may be the root tenant.
        catch (Exception)
#pragma warning restore CA1031
        {
            return TenantKind.LookupFailed;
        }
    }

    private void LogViolation(HttpContext context, Endpoint endpoint, BlocksContext blocksContext, RootTenantGuardViolation violation, bool refused)
    {
        var (subjectType, subjectId) = ResolveSubject(blocksContext);
        RootTenantGuardLog.Violation(
            _logger,
            refused ? RefusedOutcome : AuditedOutcome,
            context.Request.Method,
            (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? NoValue,
            endpoint.DisplayName ?? NoValue,
            violation,
            blocksContext.TenantId,
            subjectType,
            subjectId,
            blocksContext.Impersonated);
    }

    // The same subject the rate limit counts: user_id, then client_id.
    private static (string Type, string Id) ResolveSubject(BlocksContext blocksContext)
    {
        if (!string.IsNullOrWhiteSpace(blocksContext.UserId))
        {
            return (RateLimitSubject.UserType, blocksContext.UserId);
        }

        if (!string.IsNullOrWhiteSpace(blocksContext.ClientId))
        {
            return (RateLimitSubject.ClientType, blocksContext.ClientId);
        }

        return (NoValue, NoValue);
    }

    private enum TenantKind
    {
        NotRoot,
        Root,
        NotFound,
        LookupFailed,
    }
}

/// <summary>Why <see cref="RootTenantGuardMiddleware"/> refuses a request on the root tenant.</summary>
internal enum RootTenantGuardViolation
{
    /// <summary>A root token that is not an impersonation: a console user's own token or a machine token.</summary>
    PlainRootToken,

    /// <summary>A root token that is not an impersonation, sent with another tenant's key.</summary>
    CrossTenantRootToken,

    /// <summary>An impersonation into root whose request tenant is missing or not the root tenant.</summary>
    RequestTenantNotRoot,

    /// <summary>A tenant lookup threw, so the root tenant could not be ruled out.</summary>
    TenantLookupFailed,

    /// <summary>
    /// A tenant lookup found no tenant (its database could not be read and the tenant was not cached, or the tenant is
    /// disabled or gone), so the root tenant could not be ruled out.
    /// </summary>
    TenantNotFound,
}

internal static partial class RootTenantGuardLog
{
    [LoggerMessage(EventId = 8201, Level = LogLevel.Warning,
        Message = "Root tenant guard {Outcome}: {Method} {Route} ({Endpoint}). Reason={Reason} TenantId={TenantId} SubjectType={SubjectType} SubjectId={SubjectId} Impersonated={Impersonated}")]
    public static partial void Violation(
        ILogger logger,
        string outcome,
        string method,
        string route,
        string endpoint,
        RootTenantGuardViolation reason,
        string tenantId,
        string subjectType,
        string subjectId,
        bool impersonated);

    [LoggerMessage(EventId = 8202, Level = LogLevel.Information,
        Message = "Root tenant guard mode resolved. Mode={Mode} Source={Source}")]
    public static partial void ModeResolved(ILogger logger, RootTenantGuardMode mode, string source);

    [LoggerMessage(EventId = 8203, Level = LogLevel.Warning,
        Message = "Root tenant guard mode from {Name} is not Off, Audit or Enforce; using Audit.")]
    public static partial void InvalidMode(ILogger logger, string name);
}
