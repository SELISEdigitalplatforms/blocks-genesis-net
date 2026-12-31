using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using System.Security.Claims;
using System.Text.Json.Serialization;

namespace Blocks.Genesis;

public sealed record BlocksContext
{
    // JWT Standard Claims
    public const string ISSUER_CLAIM = "iss";
    public const string AUDIANCES_CLAIM = "aud";
    public const string ISSUED_AT_TIME_CLAIM = "iat";
    public const string NOT_BEFORE_THAT_CLAIM = "nbf";
    public const string EXPIRE_ON_CLAIM = "exp";
    public const string SUBJECT_CLAIM = "sub";

    // Custom Claims
    public const string TENANT_ID_CLAIM = "tenant_id";
    public const string ROLES_CLAIM = "roles";
    public const string USER_ID_CLAIM = "user_id";
    public const string REQUEST_URI_CLAIM = "request_uri";
    public const string TOKEN_CLAIM = "oauth";
    public const string PERMISSION_CLAIM = "permissions";
    public const string ORGANIZATION_ID_CLAIM = "org_id";
    public const string EMAIL_CLAIM = "email";
    public const string USER_NAME_CLAIM = "user_name";
    public const string DISPLAY_NAME_CLAIM = "name";
    public const string PHONE_NUMBER_CLAIM = "phone";
    public const string IMPERSONATED_CLAIM = "impersonated";
    public const string IMPERSONATION_SESSION_ID_CLAIM = "impersonation_session_id";
    public const string ORIGINAL_TENANT_ID_CLAIM = "original_tenant_id";
    public const string CLIENT_ID_CLAIM = "client_id";

    /// <summary>
    /// The IdP session this token was minted under. Standard OIDC <c>sid</c> claim.
    /// Empty for tokens with no user session, e.g. client_credentials and token exchange.
    /// </summary>
    public const string SESSION_ID_CLAIM = "sid";

    /// <summary>
    /// Signed claim that marks a token of background work (written by blocks-iam). Only the exact value <c>true</c>
    /// counts; it is removed from every accepted token of an outside identity provider.
    /// </summary>
#pragma warning disable CA1707 // Named like the other claim constants of this type (spec 6.9).
    public const string BACKGROUND_CLAIM = "blocks_background";
#pragma warning restore CA1707


    private static readonly AsyncLocal<BlocksContext?> _asyncLocalContext = new();
    private static ThreadLocal<bool> _isTestMode = new(() => false);
    private static readonly AsyncLocal<bool> _forceAsyncLocalContext = new();


    // Properties
    public string TenantId { get; private init; } = string.Empty;
    public IEnumerable<string> Roles { get; private init; } = [];
    public string UserId { get; private init; } = string.Empty;
    public DateTime ExpireOn { get; private init; } = DateTime.MinValue;
    public string RequestUri { get; private init; } = string.Empty;
    public string OAuthToken { get; private init; } = string.Empty;
    public string OrganizationId { get; private init; } = string.Empty;
    public bool IsAuthenticated { get; private init; }
    public string Email { get; private init; } = string.Empty;
    public IEnumerable<string> Permissions { get; private init; } = [];
    public string UserName { get; private init; } = string.Empty;
    public string PhoneNumber { get; private init; } = string.Empty;
    public string DisplayName { get; private init; } = string.Empty;
    public string OriginalTenantId { get; private init; } = string.Empty;
    public string ApplicationDomain { get; private init; } = string.Empty;
    public bool Impersonated { get; private init; } = false;
    public string ImpersonationSessionId { get; private init; } = string.Empty;
    public string ClientId { get; private init; } = string.Empty;
    public string SessionId { get; private init; } = string.Empty;

    /// <summary>
    /// True when the signed <see cref="BACKGROUND_CLAIM"/> is exactly <c>true</c>. Set only by
    /// <see cref="CreateFromClaimsIdentity"/>: not a parameter of <see cref="Create"/> and not sent with messages.
    /// </summary>
    [JsonIgnore]
    public bool IsBackground { get; private init; }

    // Thread-safe test mode property
    public static bool IsTestMode
    {
        get => _isTestMode.Value;
        set => _isTestMode.Value = value;
    }

    [JsonConstructor]
    private BlocksContext(
        string tenantId,
        IEnumerable<string> roles,
        string userId,
        bool isAuthenticated,
        string requestUri,
        string organizationId,
        DateTime expireOn,
        string email,
        IEnumerable<string> permissions,
        string userName,
        string phoneNumber,
        string displayName,
        string oauthToken,
        string originalTenantId,
        string applicationDomain = "",
        bool impersonated = false,
        string impersonationSessionId = "",
        string clientId = "",
        string sessionId = "")
    {
        TenantId = tenantId ?? string.Empty;
        Roles = roles ?? Array.Empty<string>();
        UserId = userId ?? string.Empty;
        IsAuthenticated = isAuthenticated;
        RequestUri = requestUri ?? string.Empty;
        OrganizationId = organizationId ?? string.Empty;
        ExpireOn = expireOn;
        Email = email ?? string.Empty;
        Permissions = permissions ?? Array.Empty<string>();
        UserName = userName ?? string.Empty;
        PhoneNumber = phoneNumber ?? string.Empty;
        DisplayName = displayName ?? string.Empty;
        OAuthToken = oauthToken ?? string.Empty;
        OriginalTenantId = originalTenantId ?? string.Empty;
        ApplicationDomain = applicationDomain ?? string.Empty;
        Impersonated = impersonated;
        ImpersonationSessionId = impersonationSessionId ?? string.Empty;
        ClientId = clientId ?? string.Empty;
        SessionId = sessionId ?? string.Empty;
    }


    /// <summary>
    /// Creates BlocksContext from ClaimsIdentity
    /// </summary>
    public static BlocksContext CreateFromClaimsIdentity(ClaimsIdentity claimsIdentity)
    {
        ArgumentNullException.ThrowIfNull(claimsIdentity);

        var httpContext = GetHttpContext();
        var domain = ResolveApplicationDomain(httpContext?.Request);

        string? originalTenantId;
        if (httpContext != null)
        {
            originalTenantId = TenantContextHelper.ResolveTenantIdAsync(httpContext.Request).GetAwaiter().GetResult();
        }
        else
        {
            originalTenantId = claimsIdentity.FindFirst(TENANT_ID_CLAIM)?.Value ?? string.Empty;
        }

        return new BlocksContext(
            tenantId: claimsIdentity.FindFirst(TENANT_ID_CLAIM)?.Value ?? string.Empty,
            roles: claimsIdentity.FindAll(claimsIdentity.RoleClaimType).Select(r => r.Value).ToArray(),
            userId: claimsIdentity.FindFirst(USER_ID_CLAIM)?.Value ?? string.Empty,
            isAuthenticated: true,
            requestUri: claimsIdentity.FindFirst(REQUEST_URI_CLAIM)?.Value ?? string.Empty,
            organizationId: claimsIdentity.FindFirst(ORGANIZATION_ID_CLAIM)?.Value ?? string.Empty,
            expireOn: DateTime.TryParse(claimsIdentity.FindFirst(EXPIRE_ON_CLAIM)?.Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var exp) ? exp : DateTime.MinValue,
            email: claimsIdentity.FindFirst(EMAIL_CLAIM)?.Value ?? string.Empty,
            permissions: claimsIdentity.FindAll(PERMISSION_CLAIM).Select(c => c.Value).ToArray(),
            userName: claimsIdentity.FindFirst(USER_NAME_CLAIM)?.Value ?? string.Empty,
            phoneNumber: claimsIdentity.FindFirst(PHONE_NUMBER_CLAIM)?.Value ?? string.Empty,
            displayName: claimsIdentity.FindFirst(DISPLAY_NAME_CLAIM)?.Value ?? string.Empty,
            oauthToken: claimsIdentity.FindFirst(TOKEN_CLAIM)?.Value ?? string.Empty,
            originalTenantId: originalTenantId ?? string.Empty,
            applicationDomain: domain,
            impersonated: claimsIdentity.FindFirst(IMPERSONATED_CLAIM)?.Value == "true",
            impersonationSessionId: claimsIdentity.FindFirst(IMPERSONATION_SESSION_ID_CLAIM)?.Value ?? string.Empty,
            clientId: claimsIdentity.FindFirst(CLIENT_ID_CLAIM)?.Value ?? string.Empty,
            sessionId: claimsIdentity.FindFirst(SESSION_ID_CLAIM)?.Value ?? string.Empty
        )
        {
            IsBackground = claimsIdentity.FindFirst(BACKGROUND_CLAIM)?.Value == "true",
        };
    }

    public static object CreateSanitizedForTransport(BlocksContext? context)
    {
        if(context == null) return new { };
        var maskedEmail = string.IsNullOrWhiteSpace(context.Email) || !context.Email.Contains('@')
                          ? "***"
                          : $"***@{context.Email.Split('@')[1]}";

        var maskedPhoneNumber = string.IsNullOrWhiteSpace(context.PhoneNumber) || context.PhoneNumber == "***"
                                ? "***"
                                : $"***{context.PhoneNumber.Substring(Math.Max(0, context.PhoneNumber.Length - 4))}";

        return new {
            context.TenantId,
            Roles = context.Roles ?? [],
            UserId = context.UserId ?? string.Empty,
            context.IsAuthenticated,
            RequestUri = context.RequestUri ?? string.Empty,
            OrganizationId = context.OrganizationId ?? string.Empty,
            context.ExpireOn,
            Email = maskedEmail,
            Permissions = context.Permissions ?? [],
            UserName = context.UserName ?? string.Empty,
            PhoneNumber = maskedPhoneNumber,
            DisplayName = context.DisplayName ?? string.Empty,
            OauthToken = string.Empty,
            OriginalTenantId = context.OriginalTenantId ?? context.TenantId ?? string.Empty,
            ApplicationDomain = context.ApplicationDomain ?? string.Empty,
            context.Impersonated,
            ClientId = context.ClientId ?? string.Empty,
            // Carried across message/gRPC hops: workers rebuild BlocksContext from this payload
            // and never see the JWT, so a claim left out here is lost to every async consumer.
            SessionId = context.SessionId ?? string.Empty,
        };
    }

    /// <summary>
    /// Creates BlocksContext from individual parameters
    /// </summary>
    public static BlocksContext Create(
        string? tenantId,
        IEnumerable<string>? roles,
        string? userId,
        bool isAuthenticated,
        string? requestUri,
        string? organizationId,
        DateTime expireOn,
        string? email,
        IEnumerable<string>? permissions,
        string? userName,
        string? phoneNumber,
        string? displayName,
        string? oauthToken,
        string? originalTenantId,
        string? applicationDomain = null,
        bool impersonated = false,
        string impersonationSessionId = "",
        string? clientId = null,
        string? sessionId = null)
    {
        return new BlocksContext(tenantId ?? string.Empty, roles ?? Enumerable.Empty<string>(), userId ?? string.Empty, isAuthenticated, requestUri ?? string.Empty,
            organizationId ?? string.Empty, expireOn, email ?? string.Empty, permissions ?? Enumerable.Empty<string>(), userName ?? string.Empty, phoneNumber ?? string.Empty, displayName ?? string.Empty, oauthToken ?? string.Empty, originalTenantId ?? string.Empty, applicationDomain ?? string.Empty, impersonated, impersonationSessionId, clientId ?? string.Empty, sessionId ?? string.Empty);
    }

    /// <summary>
    /// Gets the current BlocksContext from HTTP context or AsyncLocal storage
    /// Priority: HTTP Context (for API) > AsyncLocal (for background services/workers)
    /// </summary>
    public static BlocksContext? GetContext(BlocksContext? testValue = null)
    {
        try
        {
            // For testing scenarios
            if (IsTestMode)
                return testValue ?? _asyncLocalContext.Value;

            if (_forceAsyncLocalContext.Value && _asyncLocalContext.Value != null)
                return _asyncLocalContext.Value;

            var httpContext = GetHttpContext();
            if (httpContext?.User?.Identity is ClaimsIdentity identity && identity.IsAuthenticated)
            {
                return CreateFromClaimsIdentity(identity);
            }

            return _asyncLocalContext.Value;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Sets the context in AsyncLocal storage (for background services/workers)
    /// </summary>
    public static void SetContext(BlocksContext? context, bool changeContext = true)
    {
        _asyncLocalContext.Value = context;
        _forceAsyncLocalContext.Value = context != null && changeContext;
    }

    /// <summary>
    /// Clears the current AsyncLocal context
    /// </summary>
    public static void ClearContext()
    {
        _asyncLocalContext.Value = null;
    }

    /// <summary>
    /// Executes an action within a specific BlocksContext
    /// </summary>
    public static void ExecuteInContext(BlocksContext context, Action action)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(action);

        var previousContext = _asyncLocalContext.Value;
        try
        {
            _asyncLocalContext.Value = context;
            action();
        }
        finally
        {
            _asyncLocalContext.Value = previousContext;
        }
    }

    /// <summary>
    /// Executes a function within a specific BlocksContext
    /// </summary>
    public static T ExecuteInContext<T>(BlocksContext context, Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(func);

        var previousContext = _asyncLocalContext.Value;
        try
        {
            _asyncLocalContext.Value = context;
            return func();
        }
        finally
        {
            _asyncLocalContext.Value = previousContext;
        }
    }

    private static HttpContext? GetHttpContext()
    {
        try
        {
            return BlocksHttpContextAccessor.Instance?.HttpContext;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves application domain from HTTP request headers (Origin or Referer).
    /// 
    /// SECURITY NOTE: This method extracts and normalizes the domain but does NOT validate 
    /// it against tenant's configured applications. 
    /// 
    /// Domain validation must occur at the authentication boundary (e.g., in JWT bearer 
    /// authentication handler) using TenantContextHelper.ResolveApplicationDomain(tenant, origin, referer).
    /// 
    /// This method is primarily used for cookie naming consistency and fallback scenarios
    /// where the domain has already been validated during authentication.
    /// </summary>
    public static string ResolveApplicationDomain(HttpRequest? request)
    {
        if (request?.Headers == null)
        {
            return string.Empty;
        }

        if (request.Headers.TryGetValue("Origin", out var origin) && !StringValues.IsNullOrEmpty(origin))
        {
            return NormalizeDomain(origin.ToString());
        }

        if (request.Headers.TryGetValue("Referer", out var referer) && !StringValues.IsNullOrEmpty(referer))
        {
            return NormalizeDomain(referer.ToString());
        }

        return string.Empty;
    }

    public static string NormalizeDomain(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;

        return url.Replace("https://", "")
                 .Replace("http://", "")
                 .Split("/")[0]
                 .Split(":")[0]
                 .Trim();
    }

    public static void Cleanup()
    {
        // Release the current thread-local storage but leave the type usable,
        // so a host can clean up on shutdown without poisoning later access.
        _isTestMode.Dispose();
        _isTestMode = new ThreadLocal<bool>(() => false);
    }

}
