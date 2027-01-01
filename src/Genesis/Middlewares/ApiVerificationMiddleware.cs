using System.Security.Claims;
using System.Text.Json;
using Blocks.Genesis.Entities.Os;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Blocks.Genesis;

/// <summary>
/// Requires a captcha, an MFA code or both on every call of a named API that has a rule for this service in the
/// environment (spec 6.4). Added by <see cref="ApiVerificationExtensions.UseApiVerification"/> after the member access
/// check, so every earlier refusal comes first and uses nothing up.
/// </summary>
/// <remarks>
/// The first matching row decides:
/// <list type="number">
///   <item>no route name: next;</item>
///   <item>rules not available (no copy, or no tenant): 503;</item>
///   <item>no rule for this name and service: next;</item>
///   <item>public endpoint: the captcha for every caller, no token is looked at; a rule that requires MFA is 503;</item>
///   <item>root impersonation token: next;</item>
///   <item>no signed <c>user_id</c>: next with <c>AllowUserless</c>, otherwise <c>user_required</c>;</item>
///   <item>background mark: next with <c>AllowBackground</c>, otherwise <c>background_not_allowed</c>;</item>
///   <item>captcha required: the reCAPTCHA v3 settings are read once; settings that cannot be used: 503;</item>
///   <item>MFA required and a needed value missing: the MFA status decides <c>mfa_setup_required</c> or
///   <c>verification_required</c>;</item>
///   <item>only the captcha required and missing: <c>verification_required</c>;</item>
///   <item>captcha verified (failure: <c>captcha_invalid</c>, MFA is not contacted), then MFA verified, then next.</item>
/// </list>
/// Rows 5 to 7 read the signed claims directly; a token of an outside identity provider is never exempt through them.
/// With v3 on, the captcha is verified with v3 only, and every 403 that lists the captcha carries the v3 version, site
/// key and action (blocks-genesis-net#259, spec 6.5 and 6.6).
/// </remarks>
internal sealed class ApiVerificationMiddleware
{
    internal static readonly TimeSpan MfaTimeout = TimeSpan.FromSeconds(5);

    private const string NoValue = "-";
    private const string True = "true";

    private readonly RequestDelegate _next;
    private readonly ApiVerificationRuleCache _rules;
    private readonly ApiVerificationCaptcha _captcha;
    private readonly ILogger<ApiVerificationMiddleware> _logger;
    private readonly TimeProvider _timeProvider;

    public ApiVerificationMiddleware(
        RequestDelegate next,
        ApiVerificationRuleCache rules,
        ApiVerificationCaptcha captcha,
        ILogger<ApiVerificationMiddleware> logger,
        TimeProvider timeProvider)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _captcha = captcha ?? throw new ArgumentNullException(nameof(captcha));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var endpoint = context.GetEndpoint();
        var apiName = endpoint?.Metadata.GetMetadata<IRouteNameMetadata>()?.RouteName;
        if (endpoint is null || string.IsNullOrWhiteSpace(apiName))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        BlocksHttpContextAccessor.EnsureInitialized(context);
        var tenantId = BlocksContext.GetContext()?.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            await Unavailable(context, apiName, NoValue, ApiVerificationLog.RulesPart, "no_tenant", requiredChecks: null).ConfigureAwait(false);
            return;
        }

        var rules = await _rules.GetAsync(tenantId, context.RequestAborted).ConfigureAwait(false);
        if (rules is null)
        {
            await Unavailable(context, apiName, tenantId, ApiVerificationLog.RulesPart, "not_loaded", requiredChecks: null).ConfigureAwait(false);
            return;
        }

        var rule = rules.Find(apiName);
        if (rule is null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var requiredChecks = RequiredChecks(rule);
        var call = new Call(context, apiName, tenantId, requiredChecks);

        if (!UserRateLimitMiddleware.IsLimitedEndpoint(endpoint))
        {
            // Public: no token is looked at, so nobody is exempt. MFA needs a user, which a public call does not have.
            if (rule.RequireMfa)
            {
                await Unavailable(context, apiName, tenantId, ApiVerificationLog.MfaPart, "public_endpoint", requiredChecks).ConfigureAwait(false);
                return;
            }

            await CheckValuesAsync(call, rule, NoValue).ConfigureAwait(false);
            return;
        }

        await CheckSignedInAsync(call, rule).ConfigureAwait(false);
    }

    // Rows 5 to 7, then the values: a signed-in endpoint with a rule.
    private async Task CheckSignedInAsync(Call call, ApiVerificationRule rule)
    {
        var context = call.Context;
        var user = context.User;
        var thirdParty = JwtBearerAuthenticationExtension.IsThirdPartyTokenAccepted(context);

        if (!thirdParty && IsRootImpersonation(context, user))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var userId = SignedClaim(user, BlocksContext.USER_ID_CLAIM);
        if (string.IsNullOrWhiteSpace(userId))
        {
            if (rule.AllowUserless)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            await Refuse(call, ApiVerificationConstants.UserRequired, NoValue, withRequiredChecks: false).ConfigureAwait(false);
            return;
        }

        if (!thirdParty && string.Equals(SignedClaim(user, BlocksContext.BACKGROUND_CLAIM), True, StringComparison.Ordinal))
        {
            if (rule.AllowBackground)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            await Refuse(call, ApiVerificationConstants.BackgroundNotAllowed, userId, withRequiredChecks: false).ConfigureAwait(false);
            return;
        }

        await CheckValuesAsync(call, rule, userId).ConfigureAwait(false);
    }

    private async Task CheckValuesAsync(Call call, ApiVerificationRule rule, string userId)
    {
        var context = call.Context;
        var values = await ApiVerificationValues.ReadAsync(context.Request, rule.RequireCaptcha, rule.RequireMfa, context.RequestAborted).ConfigureAwait(false);

        // One budget for the v3 read and the captcha check; an MFA-only rule reads no v3 settings.
        using var budget = rule.RequireCaptcha ? _captcha.StartBudget() : null;
        if (budget is not null)
        {
            // Before the values are looked at: without usable settings the app could not know which token to get.
            var v3 = await _captcha.ReadV3Async(call.TenantId, budget, context.RequestAborted).ConfigureAwait(false);
            if (v3.Failure is { } reason)
            {
                await Unavailable(context, call.ApiName, call.TenantId, ApiVerificationLog.CaptchaPart, reason, call.Checks).ConfigureAwait(false);
                return;
            }

            call = call with { V3 = v3.Settings };
        }

        var captchaMissing = rule.RequireCaptcha && values.CaptchaToken is null;
        var mfaMissing = rule.RequireMfa && (values.MfaId is null || values.MfaCode is null);
        if (captchaMissing || mfaMissing)
        {
            await RefuseMissingAsync(call, rule, userId).ConfigureAwait(false);
            return;
        }

        if (budget is not null && !await VerifyCaptchaAsync(call, values.CaptchaToken!, userId, budget).ConfigureAwait(false))
        {
            return;
        }

        // The budget's timer is not kept running through MFA and the API.
        budget?.Dispose();

        if (rule.RequireMfa && !await VerifyMfaAsync(call, values.MfaId!, values.MfaCode!, userId).ConfigureAwait(false))
        {
            return;
        }

        await _next(context).ConfigureAwait(false);
    }

    // Row 8 asks the MFA status only to choose the refusal the app gets; nothing is verified or used up. Row 9 is the rest.
    private async Task RefuseMissingAsync(Call call, ApiVerificationRule rule, string userId)
    {
        var code = ApiVerificationConstants.VerificationRequired;
        if (rule.RequireMfa)
        {
            var context = call.Context;
            try
            {
                var usable = await RunMfaAsync(ResolveMfa(context), static (m, ct) => m.GetStatusAsync(ct), context.RequestAborted).ConfigureAwait(false);
                if (!usable)
                {
                    code = ApiVerificationConstants.MfaSetupRequired;
                }
            }
            catch (ApiVerificationUnavailableException ex)
            {
                await Unavailable(context, call.ApiName, call.TenantId, ApiVerificationLog.MfaPart, ex.Reason, call.Checks).ConfigureAwait(false);
                return;
            }
        }

        await Refuse(call, code, userId, withRequiredChecks: true).ConfigureAwait(false);
    }

    // True when the captcha passed; otherwise the response is already written.
    private async Task<bool> VerifyCaptchaAsync(Call call, string token, string userId, CaptchaBudget budget)
    {
        if (token.Length > ApiVerificationConstants.MaxCaptchaTokenLength)
        {
            await Refuse(call, ApiVerificationConstants.CaptchaInvalid, userId, withRequiredChecks: true).ConfigureAwait(false);
            return false;
        }

        var context = call.Context;
        var secretSource = Resolve<IApiVerificationCaptchaSecret>(context);
        var captcha = await _captcha.VerifyAsync(call.TenantId, token, call.V3, call.Action, secretSource, budget, context.RequestAborted).ConfigureAwait(false);
        if (call.V3 is not null && captcha.Outcome != CaptchaOutcome.Unavailable)
        {
            ApiVerificationLog.CaptchaV3Checked(_logger, call.ApiName, call.TenantId,
                captcha.Outcome == CaptchaOutcome.Passed ? "passed" : "rejected", captcha.Reason, captcha.Score);
        }

        switch (captcha.Outcome)
        {
            case CaptchaOutcome.Invalid:
                await Refuse(call, ApiVerificationConstants.CaptchaInvalid, userId, withRequiredChecks: true).ConfigureAwait(false);
                return false;
            case CaptchaOutcome.Unavailable:
                await Unavailable(context, call.ApiName, call.TenantId, ApiVerificationLog.CaptchaPart, captcha.Reason, call.Checks).ConfigureAwait(false);
                return false;
            default:
                return true;
        }
    }

    // True when the code is valid; otherwise the response is already written.
    private async Task<bool> VerifyMfaAsync(Call call, string mfaId, string code, string userId)
    {
        if (mfaId.Length > ApiVerificationConstants.MaxMfaIdLength || code.Length > ApiVerificationConstants.MaxMfaCodeLength)
        {
            await Refuse(call, ApiVerificationConstants.MfaInvalid, userId, withRequiredChecks: true).ConfigureAwait(false);
            return false;
        }

        var context = call.Context;
        ApiVerificationMfaResult result;
        try
        {
            result = await RunMfaAsync(ResolveMfa(context), (m, ct) => m.VerifyAsync(mfaId, code, ct), context.RequestAborted).ConfigureAwait(false);
        }
        catch (ApiVerificationUnavailableException ex)
        {
            await Unavailable(context, call.ApiName, call.TenantId, ApiVerificationLog.MfaPart, ex.Reason, call.Checks).ConfigureAwait(false);
            return false;
        }

        var refusal = result switch
        {
            ApiVerificationMfaResult.Valid => null,
            ApiVerificationMfaResult.SetupRequired => ApiVerificationConstants.MfaSetupRequired,
            ApiVerificationMfaResult.Locked => ApiVerificationConstants.MfaLocked,
            _ => ApiVerificationConstants.MfaInvalid,
        };

        if (refusal is null)
        {
            return true;
        }

        await Refuse(call, refusal, userId, withRequiredChecks: true).ConfigureAwait(false);
        return false;
    }

    private static IApiVerificationMfa? ResolveMfa(HttpContext context) => Resolve<IApiVerificationMfa>(context);

    // A service that cannot be built counts as missing: the check answers 503 instead of failing the request.
    private static T? Resolve<T>(HttpContext context) where T : class
    {
        try
        {
            return context.RequestServices?.GetService<T>();
        }
#pragma warning disable CA1031 // Any construction failure of the service's implementation is answered with 503.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// One MFA call, limited to 5 seconds and never repeated. A missing implementation, an exception or a timeout is
    /// <see cref="ApiVerificationUnavailableException"/>; only a cancellation by the caller's disconnect is rethrown.
    /// </summary>
    private async Task<T> RunMfaAsync<T>(IApiVerificationMfa? mfa, Func<IApiVerificationMfa, CancellationToken, Task<T>> call, CancellationToken requestAborted)
    {
        if (mfa is null)
        {
            throw new ApiVerificationUnavailableException("no_mfa");
        }

        using var timeout = new CancellationTokenSource(MfaTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, requestAborted);
        try
        {
            return await call(mfa, linked.Token).WaitAsync(MfaTimeout, _timeProvider, requestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (ApiVerificationUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            throw new ApiVerificationUnavailableException("timeout");
        }
#pragma warning disable CA1031 // Any failure of the MFA check is 503 (spec 6.7); only the exception type matters.
        catch (Exception)
#pragma warning restore CA1031
        {
            throw new ApiVerificationUnavailableException("error");
        }
    }

    /// <summary>Root impersonation: the signed <c>impersonated</c> is <c>true</c> and <c>original_tenant_id</c> names a root tenant.</summary>
    private static bool IsRootImpersonation(HttpContext context, ClaimsPrincipal user)
    {
        if (!string.Equals(SignedClaim(user, BlocksContext.IMPERSONATED_CLAIM), True, StringComparison.Ordinal))
        {
            return false;
        }

        var originalTenantId = SignedClaim(user, BlocksContext.ORIGINAL_TENANT_ID_CLAIM);
        if (string.IsNullOrWhiteSpace(originalTenantId))
        {
            return false;
        }

        var tenants = context.RequestServices?.GetService<ITenants>();
        return tenants?.GetTenantByID(originalTenantId)?.IsRootTenant == true;
    }

    // The first claim of that exact type on an authenticated identity: never a header, cookie, query or body value.
    private static string? SignedClaim(ClaimsPrincipal user, string type) =>
        user.Identities
            .Where(i => i.IsAuthenticated)
            .SelectMany(i => i.Claims)
            .FirstOrDefault(c => string.Equals(c.Type, type, StringComparison.Ordinal))?.Value;

    private static string RequiredChecks(ApiVerificationRule rule) =>
        (rule.RequireCaptcha, rule.RequireMfa) switch
        {
            (true, true) => ApiVerificationConstants.CaptchaCheck + ", " + ApiVerificationConstants.MfaCheck,
            (true, false) => ApiVerificationConstants.CaptchaCheck,
            _ => ApiVerificationConstants.MfaCheck,
        };

    private Task Refuse(Call call, string code, string userId, bool withRequiredChecks)
    {
        ApiVerificationLog.Refused(_logger, call.ApiName, code, call.TenantId, string.IsNullOrWhiteSpace(userId) ? NoValue : userId);
        return Write(call.Context, StatusCodes.Status403Forbidden, ApiVerificationConstants.ForbiddenMessage, code,
            withRequiredChecks ? call.Checks : null, withRequiredChecks ? call : null);
    }

    private Task Unavailable(HttpContext context, string apiName, string tenantId, string part, string reason, string? requiredChecks)
    {
        ApiVerificationLog.Unavailable(_logger, apiName, tenantId, part, reason);
        return Write(context, StatusCodes.Status503ServiceUnavailable, ApiVerificationConstants.UnavailableMessage,
            ApiVerificationConstants.VerificationUnavailable, requiredChecks);
    }

    // The body shape of TenantContextHelper.RejectRequest, with the code and the required checks added. A 403 with the
    // required checks of a call whose v3 settings are on also gets the v3 fields; v3 is read only for captcha rules.
    private static Task Write(HttpContext context, int status, string message, string code, string? requiredChecks, Call? v3Call = null)
    {
        // A caller who has left gets nothing; the exception handler ends the request.
        context.RequestAborted.ThrowIfCancellationRequested();

        var errors = new Dictionary<string, string>
        {
            { "Message", message },
            { ApiVerificationConstants.CodeField, code },
        };
        if (requiredChecks is not null)
        {
            errors[ApiVerificationConstants.RequiredChecksField] = requiredChecks;
        }

        if (v3Call?.V3 is { } v3)
        {
            errors[ApiVerificationConstants.CaptchaVersionField] = ApiVerificationConstants.CaptchaVersionV3;
            errors[ApiVerificationConstants.CaptchaSiteKeyField] = v3.SiteKey;
            errors[ApiVerificationConstants.CaptchaActionField] = v3Call.Action;
        }

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(new BaseResponse { IsSuccess = false, Errors = errors }), context.RequestAborted);
    }

    private sealed record Call(HttpContext Context, string ApiName, string TenantId, string Checks)
    {
        /// <summary>The v3 settings when v3 is on; read only for a rule that requires the captcha.</summary>
        public CaptchaV3Settings? V3 { get; init; }

        /// <summary>The v3 action of the called API.</summary>
        public string Action => ApiVerificationRule.CaptchaActionOf(ApiName);
    }
}
