using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Blocks.Genesis.Entities.Iam;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Blocks.Genesis;

internal enum CaptchaOutcome
{
    Passed = 0,
    Invalid = 1,
    Unavailable = 2,
}

/// <summary>
/// The captcha answer; <see cref="Reason"/> is a fixed word for the log line. A v3 check also carries Google's
/// <see cref="Score"/> when the answer had a numeric one (spec 6.7 of blocks-genesis-net#259).
/// </summary>
internal readonly record struct CaptchaResult(CaptchaOutcome Outcome, string Reason, double? Score = null)
{
    public static CaptchaResult Passed { get; } = new(CaptchaOutcome.Passed, "passed");

    public static CaptchaResult Invalid { get; } = new(CaptchaOutcome.Invalid, "invalid");

    public static CaptchaResult Unavailable(string reason) => new(CaptchaOutcome.Unavailable, reason);

    public static CaptchaResult PassedWith(double score) => new(CaptchaOutcome.Passed, "passed", score);

    public static CaptchaResult Rejected(string reason, double? score) => new(CaptchaOutcome.Invalid, reason, score);
}

/// <summary>Usable reCAPTCHA v3 settings of an environment (key <c>captcha-v3</c>).</summary>
internal sealed record CaptchaV3Settings(string SiteKey, string SecretId, double Threshold);

/// <summary>
/// The v3 settings read: <see cref="Settings"/> when v3 is on, <see cref="Failure"/> (a fixed 503 reason) when the
/// settings cannot be used, neither when v3 is off.
/// </summary>
internal readonly record struct CaptchaV3Read(CaptchaV3Settings? Settings, string? Failure)
{
    public static CaptchaV3Read Off { get; } = new(null, null);

    public static CaptchaV3Read On(CaptchaV3Settings settings) => new(settings, null);

    public static CaptchaV3Read Unusable(string reason) => new(null, reason);
}

/// <summary>
/// The 5 seconds that the v3 settings read and the captcha check of one call share (spec P5 of
/// blocks-genesis-net#259). The clock starts when the budget is created.
/// </summary>
internal sealed class CaptchaBudget : IDisposable
{
    private readonly CancellationTokenSource _timeout;

    internal CaptchaBudget(TimeSpan limit, TimeProvider timeProvider) => _timeout = new CancellationTokenSource(limit, timeProvider);

    public CancellationToken Token => _timeout.Token;

    public void Dispose() => _timeout.Dispose();
}

/// <summary>Where the captcha configuration of the current environment is read from.</summary>
internal interface IApiVerificationCaptchaStore
{
    /// <summary>The <c>captcha</c> rows of the environment's key/value store, with their item IDs.</summary>
    Task<IReadOnlyList<KeyValueItem<BsonDocument>>> ReadRowsAsync(CancellationToken cancellationToken);

    /// <summary>The older <c>Secrets</c> document with <c>SecretKey</c> = <c>captcha</c>, or null.</summary>
    Task<Secret?> ReadOlderDocumentAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Every <c>captcha-v3</c> row of the environment, also a row whose value is null.</summary>
    Task<IReadOnlyList<KeyValueEntry>> ReadV3RowsAsync(string tenantId, CancellationToken cancellationToken);
}

internal sealed class ApiVerificationCaptchaStore : IApiVerificationCaptchaStore
{
    internal const string OlderCollectionName = "Secrets";

    private readonly IKeyValueStore _keyValueStore;
    private readonly IDbContextProvider _dbContextProvider;

    public ApiVerificationCaptchaStore(IKeyValueStore keyValueStore, IDbContextProvider dbContextProvider)
    {
        _keyValueStore = keyValueStore ?? throw new ArgumentNullException(nameof(keyValueStore));
        _dbContextProvider = dbContextProvider ?? throw new ArgumentNullException(nameof(dbContextProvider));
    }

    // The store reads the environment of the current request context, the same tenant the check uses.
    public Task<IReadOnlyList<KeyValueItem<BsonDocument>>> ReadRowsAsync(CancellationToken cancellationToken) =>
        _keyValueStore.GetAllAsync<BsonDocument>(ApiVerificationConstants.CaptchaConfigurationKey, cancellationToken: cancellationToken);

    public async Task<Secret?> ReadOlderDocumentAsync(string tenantId, CancellationToken cancellationToken) =>
        await _dbContextProvider.GetCollection<Secret>(tenantId, OlderCollectionName)
            .Find(Builders<Secret>.Filter.Eq(s => s.SecretKey, ApiVerificationConstants.CaptchaConfigurationKey))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    // Read directly, not through IKeyValueStore: GetAllAsync leaves out a row whose value is null, which must count as damaged.
    public async Task<IReadOnlyList<KeyValueEntry>> ReadV3RowsAsync(string tenantId, CancellationToken cancellationToken) =>
        await _dbContextProvider.GetCollection<KeyValueEntry>(tenantId, MongoKeyValueStore.CollectionName)
            .Find(Builders<KeyValueEntry>.Filter.Eq(e => e.Key, ApiVerificationConstants.CaptchaV3ConfigurationKey))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}

/// <summary>
/// Verifies one captcha token of the current environment with Google reCAPTCHA or hCaptcha (spec 6.6). Neither the
/// configuration nor the secret is cached, and a failed verification is never repeated.
/// </summary>
internal sealed class ApiVerificationCaptcha
{
    internal const string HttpClientName = "Blocks.ApiVerification.Captcha";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    internal static readonly Uri RecaptchaAddress = new("https://www.google.com/recaptcha/api/siteverify");
    internal static readonly Uri HcaptchaAddress = new("https://api.hcaptcha.com/siteverify");
    private const string UnexpectedProviderAnswer = "provider_answer";

    private readonly IApiVerificationCaptchaStore _store;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;

    public ApiVerificationCaptcha(IApiVerificationCaptchaStore store, IHttpClientFactory httpClientFactory, TimeProvider timeProvider)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>Starts the 5 seconds that the v3 settings read and the check of one call share.</summary>
    public CaptchaBudget StartBudget() => new(Timeout, _timeProvider);

    /// <summary>
    /// Today's check alone, with its own 5 seconds. Only a cancellation of <paramref name="requestAborted"/> is thrown;
    /// every other failure is <see cref="CaptchaOutcome.Unavailable"/>.
    /// </summary>
    public async Task<CaptchaResult> VerifyAsync(
        string tenantId,
        string token,
        IApiVerificationCaptchaSecret? secretSource,
        CancellationToken requestAborted)
    {
        using var budget = StartBudget();
        return await VerifyAsync(tenantId, token, v3: null, action: string.Empty, secretSource, budget, requestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// v3 when <paramref name="v3"/> is given (spec 6.4 of blocks-genesis-net#259; today's configuration is not read),
    /// otherwise today's check. Secret and provider call share <paramref name="budget"/> with the settings read. Only a
    /// cancellation of <paramref name="requestAborted"/> is thrown; every other failure is <see cref="CaptchaOutcome.Unavailable"/>.
    /// </summary>
    public async Task<CaptchaResult> VerifyAsync(
        string tenantId,
        string token,
        CaptchaV3Settings? v3,
        string action,
        IApiVerificationCaptchaSecret? secretSource,
        CaptchaBudget budget,
        CancellationToken requestAborted)
    {
        ArgumentNullException.ThrowIfNull(budget);

        try
        {
            return await RunWithinAsync(
                    ct => v3 is null
                        ? VerifyCoreAsync(tenantId, token, secretSource, ct)
                        : VerifyV3CoreAsync(v3, action, token, secretSource, ct),
                    budget,
                    requestAborted)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return CaptchaResult.Unavailable("timeout");
        }
    }

    /// <summary>
    /// The v3 settings of the environment (spec 6.1 of blocks-genesis-net#259), within <paramref name="budget"/>. Not
    /// cached. A failed read, a timeout or an unusable row is <see cref="CaptchaV3Read.Unusable"/>, never off.
    /// </summary>
    public async Task<CaptchaV3Read> ReadV3Async(string tenantId, CaptchaBudget budget, CancellationToken requestAborted)
    {
        ArgumentNullException.ThrowIfNull(budget);

        try
        {
            var rows = await RunWithinAsync(ct => _store.ReadV3RowsAsync(tenantId, ct), budget, requestAborted).ConfigureAwait(false);
            return ParseV3(rows);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return CaptchaV3Read.Unusable("timeout");
        }
#pragma warning disable CA1031 // A failed read is 503, never a reason to treat v3 as off (C6).
        catch (Exception)
#pragma warning restore CA1031
        {
            return CaptchaV3Read.Unusable("v3_read_failed");
        }
    }

    // The work gets the budget and the caller's token; WaitAsync ends the wait when either is cancelled, also when the
    // work itself does not watch its token.
    private static async Task<T> RunWithinAsync<T>(Func<CancellationToken, Task<T>> work, CaptchaBudget budget, CancellationToken requestAborted)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, requestAborted);
        return await work(linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
    }

    private async Task<CaptchaResult> VerifyV3CoreAsync(CaptchaV3Settings v3, string action, string token, IApiVerificationCaptchaSecret? secretSource, CancellationToken cancellationToken)
    {
        var secret = await ReadSecretAsync(v3.SecretId, secretSource, cancellationToken).ConfigureAwait(false);
        if (secret is null)
        {
            return CaptchaResult.Unavailable("no_secret");
        }

        var (payload, failure) = await CallProviderAsync(RecaptchaAddress, secret, token, cancellationToken).ConfigureAwait(false);
        return payload is null ? CaptchaResult.Unavailable(failure!) : ReadV3ProviderAnswer(payload, action, v3.Threshold);
    }

    // Null, an empty value, an exception or no source: null (503 no_secret).
    private static async Task<string?> ReadSecretAsync(string secretId, IApiVerificationCaptchaSecret? secretSource, CancellationToken cancellationToken)
    {
        if (secretSource is null)
        {
            return null;
        }

        try
        {
            var secret = await secretSource.GetAsync(secretId, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrEmpty(secret) ? null : secret;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The service's secret source may fail in any way; that is 503.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private async Task<CaptchaResult> VerifyCoreAsync(string tenantId, string token, IApiVerificationCaptchaSecret? secretSource, CancellationToken cancellationToken)
    {
        CaptchaConfiguration? configuration;
        try
        {
            configuration = await ReadConfigurationAsync(tenantId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A failed read is 503, never a reason to use the older document (spec 6.6).
        catch (Exception)
#pragma warning restore CA1031
        {
            return CaptchaResult.Unavailable("configuration_read_failed");
        }

        if (configuration is null)
        {
            return CaptchaResult.Unavailable("no_configuration");
        }

        if (!configuration.IsComplete(out var address))
        {
            return CaptchaResult.Unavailable("incomplete_configuration");
        }

        var secret = configuration.Secret;
        if (configuration.SecretId is { } secretId)
        {
            secret = await ReadSecretAsync(secretId, secretSource, cancellationToken).ConfigureAwait(false);
            if (secret is null)
            {
                return CaptchaResult.Unavailable("no_secret");
            }
        }

        var (payload, failure) = await CallProviderAsync(address, secret!, token, cancellationToken).ConfigureAwait(false);
        return payload is null ? CaptchaResult.Unavailable(failure!) : ReadProviderAnswer(payload);
    }

    /// <summary>
    /// The first enabled <c>captcha</c> row by item ID (ordinal), or else the older document when it is enabled.
    /// A row that cannot be parsed is skipped; the two sources are never mixed.
    /// </summary>
    internal async Task<CaptchaConfiguration?> ReadConfigurationAsync(string tenantId, CancellationToken cancellationToken)
    {
        var rows = await _store.ReadRowsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in rows.OrderBy(r => r.ItemId, StringComparer.Ordinal))
        {
            if (CaptchaConfiguration.FromRow(row.Value) is { IsEnabled: true } enabled)
            {
                return enabled;
            }
        }

        var older = await _store.ReadOlderDocumentAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return CaptchaConfiguration.FromOlderDocument(older) is { IsEnabled: true } olderEnabled ? olderEnabled : null;
    }

    // The answer body of a 2xx status, or else a fixed 503 reason. One try, no redirect.
    private async Task<(string? Payload, string? Failure)> CallProviderAsync(Uri address, string secret, string token, CancellationToken cancellationToken)
    {
        try
        {
            using var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, address)
            {
                // The secret and the token go in the form body, never in the address.
                Content = new FormUrlEncodedContent(
                [
                    new KeyValuePair<string, string>("secret", secret),
                    new KeyValuePair<string, string>("response", token),
                ]),
            };
            using var response = await HttpService.SendProtocolAsync(client, request, activitySource: null, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (null, "provider_status");
            }

            return (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A connection error or any other failure of the call is 503 and is not repeated.
        catch (Exception)
#pragma warning restore CA1031
        {
            return (null, "provider_unreachable");
        }
    }

    internal static CaptchaResult ReadProviderAnswer(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("success", out var success) ||
                success.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return CaptchaResult.Unavailable(UnexpectedProviderAnswer);
            }

            if (success.GetBoolean())
            {
                return CaptchaResult.Passed;
            }

            return HasSecretError(root) ? CaptchaResult.Unavailable("provider_secret_rejected") : CaptchaResult.Invalid;
        }
        catch (JsonException)
        {
            return CaptchaResult.Unavailable(UnexpectedProviderAnswer);
        }
    }

    /// <summary>
    /// Google's answer to a v3 token (spec 6.4 of blocks-genesis-net#259); the first matching row decides. The action is
    /// compared without regard to letter case and before the score, so <c>low_score</c> always means the threshold decided.
    /// </summary>
    internal static CaptchaResult ReadV3ProviderAnswer(string payload, string action, double threshold)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("success", out var success) ||
                success.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return CaptchaResult.Unavailable(UnexpectedProviderAnswer);
            }

            double? score = root.TryGetProperty("score", out var rawScore) && rawScore.ValueKind == JsonValueKind.Number &&
                            rawScore.TryGetDouble(out var parsed) && double.IsFinite(parsed)
                ? parsed
                : null;

            if (!success.GetBoolean())
            {
                return HasSecretError(root) ? CaptchaResult.Unavailable("provider_secret_rejected") : CaptchaResult.Rejected("provider_rejected", score);
            }

            if (score is not { } value)
            {
                return CaptchaResult.Rejected("no_score", null);
            }

            if (!root.TryGetProperty("action", out var rawAction) || rawAction.ValueKind != JsonValueKind.String ||
                !string.Equals(rawAction.GetString(), action, StringComparison.OrdinalIgnoreCase))
            {
                return CaptchaResult.Rejected("wrong_action", value);
            }

            return value < threshold ? CaptchaResult.Rejected("low_score", value) : CaptchaResult.PassedWith(value);
        }
        catch (JsonException)
        {
            return CaptchaResult.Unavailable(UnexpectedProviderAnswer);
        }
    }

    // A wrong secret is the configuration's fault: a new captcha would not help the user.
    private static bool HasSecretError(JsonElement root) =>
        root.TryGetProperty("error-codes", out var codes) && codes.ValueKind == JsonValueKind.Array &&
        codes.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.String && c.GetString() is "missing-input-secret" or "invalid-input-secret");

    /// <summary>
    /// The v3 settings from the <c>captcha-v3</c> rows (spec 6.1 of blocks-genesis-net#259). Only the first row by item
    /// ID (ordinal) counts. A field of the wrong type is damaged also when v3 is off; no default is filled in.
    /// </summary>
    internal static CaptchaV3Read ParseV3(IEnumerable<KeyValueEntry> rows)
    {
        var first = rows.OrderBy(r => r.ItemId, StringComparer.Ordinal).FirstOrDefault();
        if (first is null)
        {
            return CaptchaV3Read.Off;
        }

        if (first.Value is not BsonDocument value ||
            !CaptchaConfiguration.TryBool(value, "IsEnable", out var isEnabled) ||
            !CaptchaConfiguration.TryString(value, "CaptchaKey", out var siteKey) ||
            !CaptchaConfiguration.TryString(value, "SecretId", out var secretId) ||
            !TryNumber(value, "Threshold", out var threshold))
        {
            return CaptchaV3Read.Unusable("v3_damaged");
        }

        if (!isEnabled)
        {
            return CaptchaV3Read.Off;
        }

        if (string.IsNullOrWhiteSpace(siteKey) || string.IsNullOrWhiteSpace(secretId) ||
            threshold is not { } limit || !double.IsFinite(limit) || limit < 0.0 || limit > 1.0)
        {
            return CaptchaV3Read.Unusable("v3_incomplete");
        }

        return CaptchaV3Read.On(new CaptchaV3Settings(siteKey, secretId, limit));
    }

    // Missing or null: null. Any BSON number type: its value (a decimal128 that no double can hold: not finite).
    // Another type: the row is damaged.
    private static bool TryNumber(BsonDocument row, string name, out double? value)
    {
        value = null;
        if (!row.TryGetValue(name, out var raw) || raw.IsBsonNull)
        {
            return true;
        }

        switch (raw.BsonType)
        {
            case BsonType.Int32:
                value = raw.AsInt32;
                return true;
            case BsonType.Int64:
                value = raw.AsInt64;
                return true;
            case BsonType.Double:
                value = raw.AsDouble;
                return true;
            case BsonType.Decimal128:
                value = ToDouble(raw.AsDecimal128);
                return true;
            default:
                return false;
        }
    }

    private static double ToDouble(Decimal128 number)
    {
        if (Decimal128.IsNaN(number) || Decimal128.IsInfinity(number))
        {
            return double.NaN;
        }

        try
        {
            return Decimal128.ToDouble(number);
        }
        catch (OverflowException)
        {
            return double.NaN;
        }
    }

    /// <summary>One captcha configuration, from a key/value row or from the older document.</summary>
    internal sealed record CaptchaConfiguration(bool IsEnabled, string Provider, string SiteKey, string? SecretId, string? Secret)
    {
        /// <summary>A known provider, a site key and a secret (or its ID). The same definition S3 uses.</summary>
        public bool IsComplete([NotNullWhen(true)] out Uri? address)
        {
            address = Provider.Trim().ToUpperInvariant() switch
            {
                "RECAPTCHA" => RecaptchaAddress,
                "HCAPTCHA" => HcaptchaAddress,
                _ => null,
            };

            return address is not null &&
                   !string.IsNullOrWhiteSpace(SiteKey) &&
                   (SecretId is not null || !string.IsNullOrEmpty(Secret));
        }

        /// <summary>Null when the row cannot be parsed (a field of the wrong type).</summary>
        public static CaptchaConfiguration? FromRow(BsonDocument? row)
        {
            if (row is null ||
                !TryBool(row, "IsEnable", out var isEnabled) ||
                !TryString(row, "Provider", out var provider) ||
                !TryString(row, "CaptchaKey", out var siteKey) ||
                !TryString(row, "SecretId", out var secretId))
            {
                return null;
            }

            return new CaptchaConfiguration(isEnabled, provider ?? string.Empty, siteKey ?? string.Empty,
                string.IsNullOrWhiteSpace(secretId) ? null : secretId, Secret: null);
        }

        public static CaptchaConfiguration? FromOlderDocument(Secret? document)
        {
            if (document?.KeyValuePairs is not { } values)
            {
                return null;
            }

            var isEnabled = values.TryGetValue("isEnable", out var raw) && bool.TryParse(raw, out var parsed) && parsed;
            return new CaptchaConfiguration(
                isEnabled,
                values.GetValueOrDefault("provider") ?? string.Empty,
                values.GetValueOrDefault("captchaKey") ?? string.Empty,
                SecretId: null,
                values.GetValueOrDefault("captchaSecret"));
        }

        // Missing or null: false. Another type: the row cannot be parsed.
        internal static bool TryBool(BsonDocument row, string name, out bool value)
        {
            value = false;
            if (!row.TryGetValue(name, out var raw) || raw.IsBsonNull)
            {
                return true;
            }

            if (!raw.IsBoolean)
            {
                return false;
            }

            value = raw.AsBoolean;
            return true;
        }

        // Missing or null: null. Another type: the row cannot be parsed.
        internal static bool TryString(BsonDocument row, string name, out string? value)
        {
            value = null;
            if (!row.TryGetValue(name, out var raw) || raw.IsBsonNull)
            {
                return true;
            }

            if (!raw.IsString)
            {
                return false;
            }

            value = raw.AsString;
            return true;
        }
    }
}
