namespace Blocks.Genesis;

/// <summary>
/// Header names, body fields, refusal codes and limits of the captcha and MFA check for named APIs
/// (<see cref="ApiVerificationExtensions.AddApiVerification{TCaptchaSecret}"/>). Shared with the services and apps
/// that send the values or save the rules.
/// </summary>
public static class ApiVerificationConstants
{
    /// <summary>Header that carries the captcha token.</summary>
    public const string CaptchaTokenHeader = "X-Blocks-Captcha-Token";

    /// <summary>Header that carries the MFA challenge ID.</summary>
    public const string MfaIdHeader = "X-Blocks-Mfa-Id";

    /// <summary>Header that carries the MFA code.</summary>
    public const string MfaCodeHeader = "X-Blocks-Mfa-Code";

    /// <summary>Top-level body field that carries the captcha token when its header is not sent.</summary>
    public const string CaptchaTokenField = "blocksCaptchaToken";

    /// <summary>Top-level body field that carries the MFA challenge ID when its header is not sent.</summary>
    public const string MfaIdField = "blocksMfaId";

    /// <summary>Top-level body field that carries the MFA code when its header is not sent.</summary>
    public const string MfaCodeField = "blocksMfaCode";

    /// <summary>403: a value the rule requires is missing. Nothing was verified.</summary>
    public const string VerificationRequired = "verification_required";

    /// <summary>403: the captcha token is wrong, expired, already used or too long.</summary>
    public const string CaptchaInvalid = "captcha_invalid";

    /// <summary>403: the MFA code or challenge is wrong.</summary>
    public const string MfaInvalid = "mfa_invalid";

    /// <summary>403: the user has no usable MFA method.</summary>
    public const string MfaSetupRequired = "mfa_setup_required";

    /// <summary>403: MFA is locked for the user.</summary>
    public const string MfaLocked = "mfa_locked";

    /// <summary>403: the token has no user and the rule does not allow calls without one.</summary>
    public const string UserRequired = "user_required";

    /// <summary>403: the token has the background mark and the rule does not allow background calls.</summary>
    public const string BackgroundNotAllowed = "background_not_allowed";

    /// <summary>503: the rules, the captcha or the MFA check could not be used. The API did not run.</summary>
    public const string VerificationUnavailable = "verification_unavailable";

    /// <summary>The name of the captcha check in <see cref="RequiredChecksField"/>.</summary>
    public const string CaptchaCheck = "captcha";

    /// <summary>The name of the MFA check in <see cref="RequiredChecksField"/>.</summary>
    public const string MfaCheck = "mfa";

    /// <summary><c>Message</c> of every 403 refusal.</summary>
    public const string ForbiddenMessage = "Forbidden: Verification_Required";

    /// <summary><c>Message</c> of the 503 refusal.</summary>
    public const string UnavailableMessage = "Service_Unavailable: Verification_Unavailable";

    /// <summary>Refusal field with the code. Apps decide on it, not on <c>Message</c>.</summary>
    public const string CodeField = "Code";

    /// <summary>Refusal field with every check the rule requires, in the order captcha, mfa, joined by ", ".</summary>
    public const string RequiredChecksField = "RequiredChecks";

    /// <summary>Key of the captcha configuration rows in the environment's key/value store.</summary>
    public const string CaptchaConfigurationKey = "captcha";

    /// <summary>Key of the reCAPTCHA v3 settings row in the environment's key/value store.</summary>
    public const string CaptchaV3ConfigurationKey = "captcha-v3";

    /// <summary>403 field, when v3 is on and the rule requires the captcha: the captcha version the app must send.</summary>
    public const string CaptchaVersionField = "CaptchaVersion";

    /// <summary>403 field, when v3 is on and the rule requires the captcha: the v3 site key.</summary>
    public const string CaptchaSiteKeyField = "CaptchaSiteKey";

    /// <summary>403 field, when v3 is on and the rule requires the captcha: the action of the called API
    /// (<c>ApiVerificationRule.CaptchaActionOf</c>).</summary>
    public const string CaptchaActionField = "CaptchaAction";

    /// <summary>Value of <see cref="CaptchaVersionField"/> for reCAPTCHA v3.</summary>
    public const string CaptchaVersionV3 = "v3";

    /// <summary>Path, under <c>BLOCKS_IAM_BASE_URL</c>, of the MFA status request.</summary>
    public const string MfaStatusPath = "api/mfa/api-verification/status";

    /// <summary>Path, under <c>BLOCKS_IAM_BASE_URL</c>, of the MFA verify request.</summary>
    public const string MfaVerifyPath = "api/mfa/api-verification/verify";

    /// <summary>A longer captcha token is invalid and is not sent on.</summary>
    public const int MaxCaptchaTokenLength = 8192;

    /// <summary>A longer MFA challenge ID is invalid and is not sent on.</summary>
    public const int MaxMfaIdLength = 256;

    /// <summary>A longer MFA code is invalid and is not sent on.</summary>
    public const int MaxMfaCodeLength = 64;

    /// <summary>Largest body (1 MB) whose fields are read; a larger body is passed on unread.</summary>
    public const int MaxBodyBytes = 1_048_576;
}
