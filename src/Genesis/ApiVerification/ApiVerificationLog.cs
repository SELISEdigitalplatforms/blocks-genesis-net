using Microsoft.Extensions.Logging;

namespace Blocks.Genesis;

/// <summary>
/// The log lines of the captcha and MFA check. None carries a captcha token, an MFA value, a secret, an access token,
/// a body or an exception message.
/// </summary>
internal static partial class ApiVerificationLog
{
    internal const string RulesPart = "rules";
    internal const string CaptchaPart = "captcha";
    internal const string MfaPart = "mfa";

    [LoggerMessage(EventId = 8401, Level = LogLevel.Information,
        Message = "API verification refused: {ApiName}. Code={Code} TenantId={TenantId} UserId={UserId}")]
    public static partial void Refused(ILogger logger, string apiName, string code, string tenantId, string userId);

    [LoggerMessage(EventId = 8402, Level = LogLevel.Warning,
        Message = "API verification unavailable: {ApiName}. TenantId={TenantId} Part={Part} Reason={Reason}")]
    public static partial void Unavailable(ILogger logger, string apiName, string tenantId, string part, string reason);

    [LoggerMessage(EventId = 8403, Level = LogLevel.Warning,
        Message = "API verification rules could not be read. TenantId={TenantId} Exception={ExceptionType} UsesOlderCopy={UsesOlderCopy}")]
    public static partial void RulesReadFailed(ILogger logger, string tenantId, string exceptionType, bool usesOlderCopy);

    [LoggerMessage(EventId = 8404, Level = LogLevel.Information,
        Message = "API verification is on. Rules are read for Service={Service}")]
    public static partial void Started(ILogger logger, string service);

    /// <summary>A completed reCAPTCHA v3 check: <paramref name="result"/> <c>passed</c> or <c>rejected</c>, a fixed reason and
    /// Google's score when the answer had a numeric one.</summary>
    [LoggerMessage(EventId = 8405, Level = LogLevel.Information,
        Message = "API verification captcha v3 checked: {ApiName}. TenantId={TenantId} Result={Result} Reason={Reason} Score={Score}")]
    public static partial void CaptchaV3Checked(ILogger logger, string apiName, string tenantId, string result, string reason, double? score);
}
