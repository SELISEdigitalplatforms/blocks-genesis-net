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

/// <summary>The captcha answer; <see cref="Reason"/> is a fixed word for the 503 log line.</summary>
internal readonly record struct CaptchaResult(CaptchaOutcome Outcome, string Reason)
{
    public static CaptchaResult Passed { get; } = new(CaptchaOutcome.Passed, "passed");

    public static CaptchaResult Invalid { get; } = new(CaptchaOutcome.Invalid, "invalid");

    public static CaptchaResult Unavailable(string reason) => new(CaptchaOutcome.Unavailable, reason);
}

/// <summary>Where the captcha configuration of the current environment is read from.</summary>
internal interface IApiVerificationCaptchaStore
{
    /// <summary>The <c>captcha</c> rows of the environment's key/value store, with their item IDs.</summary>
    Task<IReadOnlyList<KeyValueItem<BsonDocument>>> ReadRowsAsync(CancellationToken cancellationToken);

    /// <summary>The older <c>Secrets</c> document with <c>SecretKey</c> = <c>captcha</c>, or null.</summary>
    Task<Secret?> ReadOlderDocumentAsync(string tenantId, CancellationToken cancellationToken);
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

    private readonly IApiVerificationCaptchaStore _store;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;

    public ApiVerificationCaptcha(IApiVerificationCaptchaStore store, IHttpClientFactory httpClientFactory, TimeProvider timeProvider)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    /// Configuration, secret and provider call together get 5 seconds. Only a cancellation of
    /// <paramref name="requestAborted"/> is thrown; every other failure is <see cref="CaptchaOutcome.Unavailable"/>.
    /// </summary>
    public async Task<CaptchaResult> VerifyAsync(
        string tenantId,
        string token,
        IApiVerificationCaptchaSecret? secretSource,
        CancellationToken requestAborted)
    {
        using var timeout = new CancellationTokenSource(Timeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, requestAborted);
        try
        {
            return await VerifyCoreAsync(tenantId, token, secretSource, linked.Token)
                .WaitAsync(Timeout, _timeProvider, requestAborted)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return CaptchaResult.Unavailable("timeout");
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
            if (secretSource is null)
            {
                return CaptchaResult.Unavailable("no_secret");
            }

            try
            {
                secret = await secretSource.GetAsync(secretId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // The service's secret source may fail in any way; that is 503.
            catch (Exception)
#pragma warning restore CA1031
            {
                return CaptchaResult.Unavailable("no_secret");
            }

            if (string.IsNullOrEmpty(secret))
            {
                return CaptchaResult.Unavailable("no_secret");
            }
        }

        return await CallProviderAsync(address, secret!, token, cancellationToken).ConfigureAwait(false);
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

    private async Task<CaptchaResult> CallProviderAsync(Uri address, string secret, string token, CancellationToken cancellationToken)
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
                return CaptchaResult.Unavailable("provider_status");
            }

            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ReadProviderAnswer(payload);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A connection error or any other failure of the call is 503 and is not repeated.
        catch (Exception)
#pragma warning restore CA1031
        {
            return CaptchaResult.Unavailable("provider_unreachable");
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
                return CaptchaResult.Unavailable("provider_answer");
            }

            if (success.GetBoolean())
            {
                return CaptchaResult.Passed;
            }

            // A wrong secret is the configuration's fault: a new captcha would not help the user.
            if (root.TryGetProperty("error-codes", out var codes) && codes.ValueKind == JsonValueKind.Array &&
                codes.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.String &&
                                                c.GetString() is "missing-input-secret" or "invalid-input-secret"))
            {
                return CaptchaResult.Unavailable("provider_secret_rejected");
            }

            return CaptchaResult.Invalid;
        }
        catch (JsonException)
        {
            return CaptchaResult.Unavailable("provider_answer");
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
        private static bool TryBool(BsonDocument row, string name, out bool value)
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
        private static bool TryString(BsonDocument row, string name, out string? value)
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
