#pragma warning disable CA1707, CA2007 // same naming and await style as the other test kits
using Blocks.Genesis;
using Blocks.Genesis.Entities.Iam;
using Blocks.Genesis.Entities.Os;
using MongoDB.Bson;
using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace XUnitTest.ApiVerificationChecks;

/// <summary>Rules per environment and service. Counts reads, can fail, and can hold reads until released.</summary>
internal sealed class FakeRuleReader : IApiVerificationRuleReader
{
    private readonly ConcurrentDictionary<string, List<ApiVerificationRule>> _rules = new(StringComparer.Ordinal);
    private int _reads;

    public int Reads => Volatile.Read(ref _reads);

    public Exception? Failure { get; set; }

    public Task? Gate { get; set; }

    public List<(string TenantId, string Service)> Calls { get; } = [];

    public FakeRuleReader Set(string tenantId, params ApiVerificationRule[] rules)
    {
        _rules[tenantId] = rules.ToList();
        return this;
    }

    public async Task<IReadOnlyList<ApiVerificationRule>> ReadAsync(string tenantId, string service, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reads);
        lock (Calls)
        {
            Calls.Add((tenantId, service));
        }

        if (Gate is { } gate)
        {
            await gate.WaitAsync(cancellationToken);
        }
        else
        {
            await Task.Yield();
        }

        if (Failure is { } failure)
        {
            throw failure;
        }

        // The Mongo reader filters by service; the fake returns all so the rule set's own filter is tested too.
        return _rules.TryGetValue(tenantId, out var rules) ? rules.ToList() : [];
    }

    public static ApiVerificationRule Rule(
        string apiName,
        bool captcha = false,
        bool mfa = false,
        bool allowUserless = false,
        bool allowBackground = false,
        string service = ApiVerificationKit.Service,
        string? itemId = null) => new()
        {
            ItemId = itemId ?? Guid.NewGuid().ToString(),
            ApiName = apiName,
            ApiNameKey = ApiVerificationRule.KeyOf(apiName),
            Service = service,
            RequireCaptcha = captcha,
            RequireMfa = mfa,
            AllowUserless = allowUserless,
            AllowBackground = allowBackground,
        };
}

/// <summary>Captcha configuration rows and the older document, programmable; counts reads.</summary>
internal sealed class FakeCaptchaStore : IApiVerificationCaptchaStore
{
    public List<KeyValueItem<BsonDocument>> Rows { get; } = [];

    public Secret? Older { get; set; }

    public Exception? RowsFailure { get; set; }

    public Exception? OlderFailure { get; set; }

    public Task? Gate { get; set; }

    public int RowReads { get; private set; }

    public int OlderReads { get; private set; }

    /// <summary>The <c>captcha-v3</c> rows of the environment (none by default, so v3 is off).</summary>
    public List<KeyValueEntry> V3Rows { get; } = [];

    public Exception? V3Failure { get; set; }

    public Task? V3Gate { get; set; }

    public int V3Reads => Volatile.Read(ref _v3Reads);

    public List<string> V3Tenants { get; } = [];

    private int _v3Reads;

    public async Task<IReadOnlyList<KeyValueEntry>> ReadV3RowsAsync(string tenantId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _v3Reads);
        lock (V3Tenants)
        {
            V3Tenants.Add(tenantId);
        }

        if (V3Gate is { } gate)
        {
            await gate.WaitAsync(cancellationToken);
        }

        if (V3Failure is { } failure)
        {
            throw failure;
        }

        return V3Rows.ToList();
    }

    public FakeCaptchaStore AddV3Row(string itemId, BsonValue value)
    {
        V3Rows.Add(new KeyValueEntry { ItemId = itemId, Key = "captcha-v3", Value = value });
        return this;
    }

    /// <summary>A v3 settings value; a null argument leaves the field out.</summary>
    public static BsonDocument V3Row(bool? enabled = true, string? siteKey = "example-site-key", string? secretId = "v3-secret-id", BsonValue? threshold = null)
    {
        var row = new BsonDocument();
        if (enabled is { } isEnabled)
        {
            row.Add("IsEnable", isEnabled);
        }

        if (siteKey is not null)
        {
            row.Add("CaptchaKey", siteKey);
        }

        if (secretId is not null)
        {
            row.Add("SecretId", secretId);
        }

        row.Add("Threshold", threshold ?? new BsonDouble(0.5));
        return row;
    }

    public async Task<IReadOnlyList<KeyValueItem<BsonDocument>>> ReadRowsAsync(CancellationToken cancellationToken)
    {
        RowReads++;
        if (Gate is { } gate)
        {
            await gate.WaitAsync(cancellationToken);
        }

        if (RowsFailure is { } failure)
        {
            throw failure;
        }

        return Rows.ToList();
    }

    public Task<Secret?> ReadOlderDocumentAsync(string tenantId, CancellationToken cancellationToken)
    {
        OlderReads++;
        return OlderFailure is { } failure ? Task.FromException<Secret?>(failure) : Task.FromResult(Older);
    }

    public FakeCaptchaStore AddRow(string itemId, BsonDocument value)
    {
        Rows.Add(new KeyValueItem<BsonDocument>(itemId, "captcha", value, [], DateTime.UtcNow, DateTime.UtcNow, null, null, "default"));
        return this;
    }

    public static BsonDocument Row(bool enabled = true, string provider = "recaptcha", string siteKey = "site-key", string? secretId = "secret-1") =>
        new()
        {
            { "IsEnable", enabled },
            { "Provider", provider },
            { "CaptchaKey", siteKey },
            { "SecretId", secretId is null ? BsonNull.Value : secretId },
        };

    public static Secret OlderDocument(string isEnable = "true", string provider = "hcaptcha", string siteKey = "older-site", string? secret = "older-secret")
    {
        var values = new Dictionary<string, string> { ["isEnable"] = isEnable, ["provider"] = provider, ["captchaKey"] = siteKey };
        if (secret is not null)
        {
            values["captchaSecret"] = secret;
        }

        return new Secret { SecretKey = "captcha", KeyValuePairs = values };
    }
}

/// <summary>An HTTP handler that records each request (with its body) and answers with the programmed function.</summary>
internal sealed class RecordingHandler : HttpMessageHandler
{
    public List<RecordedRequest> Requests { get; } = [];

    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
        (_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{\"success\":true}"));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase), body, request.Content?.Headers.ContentType?.MediaType));
        }

        return await Respond(request, cancellationToken);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string? Body, string? ContentType);

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public List<string> Names { get; } = [];

    public HttpClient CreateClient(string name)
    {
        Names.Add(name);
        return new HttpClient(handler, disposeHandler: false);
    }
}

/// <summary>A service's own MFA version: records the calls into a shared order list.</summary>
internal sealed class FakeMfa : IApiVerificationMfa
{
    public List<string> Order { get; set; } = [];

    public bool Usable { get; set; } = true;

    public ApiVerificationMfaResult? Result { get; set; }

    public Exception? Failure { get; set; }

    public Task? Gate { get; set; }

    public int StatusCalls => Order.Count(o => o == "mfa-status");

    public int VerifyCalls => Order.Count(o => o.StartsWith("mfa-verify", StringComparison.Ordinal));

    public async Task<bool> GetStatusAsync(CancellationToken cancellationToken)
    {
        lock (Order) { Order.Add("mfa-status"); }
        await Wait(cancellationToken);
        return Failure is null ? Usable : throw Failure;
    }

    public async Task<ApiVerificationMfaResult> VerifyAsync(string mfaId, string code, CancellationToken cancellationToken)
    {
        lock (Order) { Order.Add($"mfa-verify:{mfaId}:{code}"); }
        await Wait(cancellationToken);
        if (Failure is not null)
        {
            throw Failure;
        }

        return Result ?? (mfaId == ApiVerificationKit.MfaId && code == ApiVerificationKit.MfaCode ? ApiVerificationMfaResult.Valid : ApiVerificationMfaResult.Invalid);
    }

    private async Task Wait(CancellationToken cancellationToken)
    {
        if (Gate is { } gate)
        {
            await gate.WaitAsync(cancellationToken);
        }
    }
}

/// <summary>What the service's captcha secret source answers; one per test host.</summary>
internal sealed class CaptchaSecretState
{
    private int _calls;

    public string? Value { get; set; } = ApiVerificationKit.CaptchaSecret;

    public Exception? Failure { get; set; }

    public int Calls => Volatile.Read(ref _calls);

    public void Called() => Interlocked.Increment(ref _calls);
}

/// <summary>The service's captcha secret source, built by the container like a real one.</summary>
internal sealed class FakeCaptchaSecret(CaptchaSecretState state) : IApiVerificationCaptchaSecret
{
    public Task<string?> GetAsync(string secretId, CancellationToken cancellationToken)
    {
        state.Called();
        return state.Failure is { } failure ? Task.FromException<string?>(failure) : Task.FromResult(state.Value);
    }
}

internal static class ApiVerificationKit
{
    public const string Service = "av-test";
    public const string GoodCaptcha = "good-captcha-token";
    public const string CaptchaSecret = "captcha-secret-value-9f1";
    public const string MfaId = "c1";
    public const string MfaCode = "012345";

    /// <summary>A reCAPTCHA v3 answer body.</summary>
    public static string V3Answer(double score, string action) =>
        "{\"success\":true,\"score\":" + score.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"action\":\"" + action + "\"}";

    /// <summary>A recaptcha answer: success for <see cref="GoodCaptcha"/>, otherwise failure.</summary>
    public static async Task<HttpResponseMessage> ProviderAnswer(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var form = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        return RecordingHandler.Json(HttpStatusCode.OK, form.Contains("response=" + GoodCaptcha, StringComparison.Ordinal)
            ? "{\"success\":true}"
            : "{\"success\":false,\"error-codes\":[\"invalid-input-response\"]}");
    }
}
