using MongoDB.Bson.Serialization.Attributes;

namespace Blocks.Genesis.Entities.Os;

/// <summary>
/// Which checks one named API of one service needs, in the environment's own database (collection
/// <see cref="CollectionName"/>). blocks-os saves the rules; the captcha and MFA check only reads them.
/// </summary>
[BsonIgnoreExtraElements]
public class ApiVerificationRule
{
    /// <summary>The collection in the environment's database.</summary>
    public const string CollectionName = "ApiVerificationRules";

    [BsonId]
    public string ItemId { get; set; } = string.Empty;

    /// <summary>The API name as written in the code (the route name).</summary>
    public string ApiName { get; set; } = string.Empty;

    /// <summary><see cref="KeyOf"/> of <see cref="ApiName"/>; the rules are matched on it.</summary>
    public string ApiNameKey { get; set; } = string.Empty;

    /// <summary>Exactly the <c>ServiceName</c> of the service that owns the API.</summary>
    public string Service { get; set; } = string.Empty;

    public bool RequireCaptcha { get; set; }

    public bool RequireMfa { get; set; }

    /// <summary>A token without a user (for example a client credential) passes without a check.</summary>
    public bool AllowUserless { get; set; }

    /// <summary>A token with the background mark passes without a check.</summary>
    public bool AllowBackground { get; set; }

    public DateTime CreatedDate { get; set; }

    public DateTime LastUpdatedDate { get; set; }

    public string? CreatedBy { get; set; }

    public string? LastUpdatedBy { get; set; }

    /// <summary>The match key of an API name: trimmed and lower-case invariant, so letter case does not matter.</summary>
    public static string KeyOf(string? apiName) =>
#pragma warning disable CA1308 // The stored key format is lower case (spec 6.2); it is compared ordinally, never shown.
        (apiName ?? string.Empty).Trim().ToLowerInvariant();
#pragma warning restore CA1308

    /// <summary>
    /// The reCAPTCHA v3 action of an API name: <see cref="KeyOf"/>, with every character other than <c>a</c> to <c>z</c> and
    /// <c>0</c> to <c>9</c> replaced by <c>_</c>. Nothing is shortened or merged; Google's action is compared with it
    /// without regard to letter case.
    /// </summary>
    public static string CaptchaActionOf(string? apiName)
    {
        var key = KeyOf(apiName);
        return string.Create(key.Length, key, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = c is (>= 'a' and <= 'z') or (>= '0' and <= '9') ? c : '_';
            }
        });
    }
}
