namespace Blocks.Genesis;

/// <summary>
/// Gives the captcha secret that a captcha configuration names by <c>SecretId</c>. The service implements it, for
/// example with Blocks Secrets for the current environment; it is also called on public APIs without a signed-in user.
/// </summary>
public interface IApiVerificationCaptchaSecret
{
    /// <summary>The secret value, or null when there is none. Null, an empty value or an exception refuses the call
    /// with <c>503 verification_unavailable</c>. The value is not cached.</summary>
    Task<string?> GetAsync(string secretId, CancellationToken cancellationToken);
}

/// <summary>
/// The MFA part of the check, for the user of the current request. The package registers an HTTP version that calls
/// blocks-iam; a service may register its own, which then wins.
/// </summary>
public interface IApiVerificationMfa
{
    /// <summary>True when the user has a usable MFA method.</summary>
    Task<bool> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Verifies the code of the challenge <paramref name="mfaId"/>.</summary>
    Task<ApiVerificationMfaResult> VerifyAsync(string mfaId, string code, CancellationToken cancellationToken);
}

/// <summary>Answer of <see cref="IApiVerificationMfa.VerifyAsync"/>.</summary>
public enum ApiVerificationMfaResult
{
    /// <summary>The code is right: the call goes on.</summary>
    Valid = 0,

    /// <summary>403 <c>mfa_invalid</c>.</summary>
    Invalid = 1,

    /// <summary>403 <c>mfa_setup_required</c>.</summary>
    SetupRequired = 2,

    /// <summary>403 <c>mfa_locked</c>.</summary>
    Locked = 3,
}
