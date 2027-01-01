#pragma warning disable CA1707, CA2007 // same naming and await style as the other tests
using Blocks.Genesis;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using System.Diagnostics;
using System.Net;
using System.Text;
using XUnitTest.MemberAccessChecks;
using static XUnitTest.Middlewares.ApiVerificationPipelineTests;

namespace XUnitTest.ApiVerificationChecks;

/// <summary>
/// C16: log lines and traces of a passed, a refused and a failed call carry none of the three values, the captcha
/// secret, the access token or the body; and each line has its event id (spec 6.9).
/// </summary>
[Collection("BlocksAuthStaticState")]
public class ApiVerificationLogTests
{
    private const string User = "tenant_id=t-prod;user_id=u1";
    private const string Captcha = "good-captcha-token";
    private const string MfaId = "c1";
    private const string MfaCode = "012345";
    private const string AccessToken = "eyJhbGciOi.access-token-payload.signature";
    private const string BodySecret = "body-only-value-7731";

    private static readonly string[] Forbidden = [Captcha, MfaCode, ApiVerificationKit.CaptchaSecret, AccessToken, BodySecret, "\"blocksMfaId\":\"c1\""];

    private static Dictionary<string, string> Headers(string captcha = Captcha) => new()
    {
        [ApiVerificationConstants.CaptchaTokenHeader] = captcha,
        ["Authorization"] = "Bearer " + AccessToken,
    };

    private static string Body() => "{\"blocksMfaId\":\"" + MfaId + "\",\"blocksMfaCode\":\"" + MfaCode + "\",\"note\":\"" + BodySecret + "\"}";

    [Fact]
    public async Task PassedRefusedAndFailedCalls_NoValueInLogsOrTraces()
    {
        var tags = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (tags)
                {
                    tags.Add(activity.DisplayName + "|" + string.Join("|", activity.TagObjects.Select(t => $"{t.Key}={t.Value}")));
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        await using var host = await AvHost.StartAsync();

        // Passed.
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, Headers(), Body())).StatusCode);

        // Refused: wrong captcha (8401), and wrong MFA code (8401).
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, Headers("wrong-captcha-value"), Body())).StatusCode);
        host.Mfa.Result = ApiVerificationMfaResult.Invalid;
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, Headers(), Body())).StatusCode);

        // Failed: MFA throws with the values in its message (8402).
        host.Mfa.Result = null;
        host.Mfa.Failure = new InvalidOperationException("failed for " + MfaCode + " " + Captcha + " " + AccessToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, Headers(), Body())).StatusCode);

        var refused = host.Logs.WithId(8401);
        Assert.Equal(2, refused.Count);
        Assert.Contains("os.example.delete. Code=captcha_invalid TenantId=t-prod UserId=u1", refused[0].Message);
        Assert.Contains("Code=mfa_invalid", refused[1].Message);
        Assert.Contains("os.example.delete. TenantId=t-prod Part=mfa Reason=error", Assert.Single(host.Logs.WithId(8402)).Message);

        var logText = string.Join("\n", host.Logs.Entries.Select(e => e.Message + "|" + e.Exception));
        string traceText;
        lock (tags)
        {
            traceText = string.Join("\n", tags);
        }

        foreach (var value in Forbidden)
        {
            Assert.DoesNotContain(value, logText, StringComparison.Ordinal);
            Assert.DoesNotContain(value, traceText, StringComparison.Ordinal);
        }
    }

    // 8403 names the exception type only, never its message.
    [Fact]
    public async Task RulesReadFailure_TypeOnly()
    {
        await using var host = await AvHost.StartAsync();
        host.Rules.Failure = new TimeoutException("connection string mongodb://user:" + ApiVerificationKit.CaptchaSecret + "@db");

        await host.SendAsync(HttpMethod.Post, "/api/av-test/norule", User);

        var line = Assert.Single(host.Logs.WithId(8403));
        Assert.Contains("TenantId=t-prod Exception=TimeoutException UsesOlderCopy=False", line.Message);
        Assert.Null(line.Exception);
        Assert.DoesNotContain(ApiVerificationKit.CaptchaSecret, line.Message, StringComparison.Ordinal);
        Assert.Contains("Part=rules Reason=not_loaded", Assert.Single(host.Logs.WithId(8402)).Message);
    }

    // The captcha secret source throwing with the secret in its message: 503 with a fixed reason.
    [Fact]
    public async Task CaptchaSecretFailure_FixedReason()
    {
        await using var host = await AvHost.StartAsync();
        host.Secret.Failure = new InvalidOperationException(ApiVerificationKit.CaptchaSecret);

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User, Headers());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var line = Assert.Single(host.Logs.WithId(8402));
        Assert.Contains("Part=captcha Reason=no_secret", line.Message);
        Assert.DoesNotContain(ApiVerificationKit.CaptchaSecret, string.Join("\n", host.Logs.Entries.Select(e => e.Message + e.Exception)), StringComparison.Ordinal);
    }

    // Levels: 8401 and 8404 Information, 8402 and 8403 Warning.
    [Fact]
    public void EventIdsAndLevels()
    {
        var logs = new RecordingLogger();
        ApiVerificationLog.Refused(logs, "a", "b", "c", "d");
        ApiVerificationLog.Unavailable(logs, "a", "b", "c", "d");
        ApiVerificationLog.RulesReadFailed(logs, "a", "b", true);
        ApiVerificationLog.Started(logs, "svc");

        Assert.Equal(
            [(8401, "Information"), (8402, "Warning"), (8403, "Warning"), (8404, "Information")],
            logs.Entries.Select(e => (e.EventId, e.Level.ToString())));
    }

    // ---- reCAPTCHA v3 (blocks-genesis-net#259, spec 6.7) ----

    private static AvHost WithV3Answer(AvHost host, string answer)
    {
        host.CaptchaStore.AddV3Row("v3-1", FakeCaptchaStore.V3Row());
        host.Provider.Respond = (_, _) => Task.FromResult(RecordingHandler.Json(HttpStatusCode.OK, answer));
        return host;
    }

    // H9, C1 to C4: one 8405 line per completed v3 check, with each reason, and the score when Google gave a number.
    [Theory]
    [InlineData("{\"success\":true,\"score\":0.5,\"action\":\"os_example_captcha\"}", "passed", "Result=passed Reason=passed Score=0.5", 0)]
    [InlineData("{\"success\":true,\"score\":0.49,\"action\":\"os_example_captcha\"}", "low_score", "Result=rejected Reason=low_score Score=0.49", 1)]
    [InlineData("{\"success\":true,\"score\":0.9,\"action\":\"os_example_delete\"}", "wrong_action", "Result=rejected Reason=wrong_action Score=0.9", 1)]
    [InlineData("{\"success\":true,\"action\":\"os_example_captcha\"}", "no_score", "Result=rejected Reason=no_score Score=(null)", 1)]
    [InlineData("{\"success\":false,\"error-codes\":[\"invalid-input-response\"]}", "provider_rejected", "Result=rejected Reason=provider_rejected Score=(null)", 1)]
    public async Task V3_Check_Logs8405(string answer, string reason, string expected, int refusals)
    {
        await using var host = WithV3Answer(await AvHost.StartAsync(), answer);

        await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User, Headers());

        var line = Assert.Single(host.Logs.WithId(8405));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("os.example.captcha. TenantId=t-prod " + expected, line.Message, StringComparison.Ordinal);
        Assert.Contains("Reason=" + reason, line.Message, StringComparison.Ordinal);
        Assert.Equal(refusals, host.Logs.WithId(8401).Count);
        Assert.Empty(host.Logs.WithId(8402));
    }

    // 6.7: a 503 writes 8402 with part captcha and a fixed reason, and no 8405; a missing or too long token writes no 8405.
    [Theory]
    [InlineData("incomplete", "Reason=v3_incomplete")]
    [InlineData("damaged", "Reason=v3_damaged")]
    [InlineData("read_failed", "Reason=v3_read_failed")]
    [InlineData("no_secret", "Reason=no_secret")]
    [InlineData("secret_rejected", "Reason=provider_secret_rejected")]
    [InlineData("status", "Reason=provider_status")]
    public async Task V3_Unavailable_8402_No8405(string kind, string reason)
    {
        await using var host = WithV3Answer(await AvHost.StartAsync(), "{\"success\":false,\"error-codes\":[\"invalid-input-secret\"]}");
        switch (kind)
        {
            case "incomplete":
                host.CaptchaStore.V3Rows[0].Value = FakeCaptchaStore.V3Row(secretId: null);
                break;
            case "damaged":
                host.CaptchaStore.V3Rows[0].Value = new BsonString("x");
                break;
            case "read_failed":
                host.CaptchaStore.V3Failure = new TimeoutException("mongodb://user:" + ApiVerificationKit.CaptchaSecret + "@db");
                break;
            case "no_secret":
                host.Secret.Value = null;
                break;
            case "status":
                host.Provider.Respond = (_, _) => Task.FromResult(RecordingHandler.Json(HttpStatusCode.BadGateway, "{}"));
                break;
        }

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User, Headers());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("os.example.captcha. TenantId=t-prod Part=captcha " + reason, Assert.Single(host.Logs.WithId(8402)).Message, StringComparison.Ordinal);
        Assert.Empty(host.Logs.WithId(8405));
        Assert.DoesNotContain(ApiVerificationKit.CaptchaSecret, string.Join("\n", host.Logs.Entries.Select(e => e.Message + e.Exception)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task V3_MissingOrTooLongToken_No8405()
    {
        await using var host = WithV3Answer(await AvHost.StartAsync(), "{\"success\":true,\"score\":0.9,\"action\":\"os_example_captcha\"}");

        await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User);
        await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User, Headers(new string('x', ApiVerificationConstants.MaxCaptchaTokenLength + 1)));

        Assert.Equal(2, host.Logs.WithId(8401).Count);
        Assert.Empty(host.Logs.WithId(8405));
    }

    // C12: passed, refused and failed v3 calls: no token or secret in any log line or trace.
    [Fact]
    public async Task V3_PassedRefusedAndFailed_NoTokenOrSecretInLogsOrTraces()
    {
        var tags = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (tags)
                {
                    tags.Add(activity.DisplayName + "|" + string.Join("|", activity.TagObjects.Select(t => $"{t.Key}={t.Value}")));
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        await using var host = WithV3Answer(await AvHost.StartAsync(), "{\"success\":true,\"score\":0.9,\"action\":\"os_example_captcha\"}");

        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User, Headers(), Body())).StatusCode);
        host.Provider.Respond = (_, _) => Task.FromResult(RecordingHandler.Json(HttpStatusCode.OK, "{\"success\":true,\"score\":0.1,\"action\":\"os_example_captcha\"}"));
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User, Headers(), Body())).StatusCode);
        host.Provider.Respond = (_, _) => throw new HttpRequestException("failed for " + Captcha + " " + ApiVerificationKit.CaptchaSecret);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User, Headers(), Body())).StatusCode);

        Assert.Equal(2, host.Logs.WithId(8405).Count);
        var logText = string.Join("\n", host.Logs.Entries.Select(e => e.Message + "|" + e.Exception));
        string traceText;
        lock (tags)
        {
            traceText = string.Join("\n", tags);
        }

        foreach (var value in Forbidden.Append("v3-secret-id"))
        {
            Assert.DoesNotContain(value, logText, StringComparison.Ordinal);
            Assert.DoesNotContain(value, traceText, StringComparison.Ordinal);
        }
    }

    // 8405: Information, and Score is a numeric property (null when Google gave no number).
    [Fact]
    public void V3_8405_LevelAndNumericScore()
    {
        var logs = new StateLogger();
        ApiVerificationLog.CaptchaV3Checked(logs, "a", "t", "passed", "passed", 0.7);
        ApiVerificationLog.CaptchaV3Checked(logs, "a", "t", "rejected", "no_score", null);

        Assert.Equal([8405, 8405], logs.Entries.Select(e => e.EventId));
        Assert.All(logs.Entries, e => Assert.Equal(LogLevel.Information, e.Level));
        Assert.Equal(0.7, Assert.IsType<double>(logs.Entries[0].State["Score"]));
        Assert.Null(logs.Entries[1].State["Score"]);
        Assert.Equal(["ApiName", "TenantId", "Result", "Reason", "Score", "{OriginalFormat}"], logs.Entries[0].State.Keys);
    }

    private sealed class StateLogger : ILogger
    {
        public List<(int EventId, LogLevel Level, Dictionary<string, object?> State)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state as IEnumerable<KeyValuePair<string, object?>> ?? [];
            Entries.Add((eventId.Id, logLevel, values.ToDictionary(p => p.Key, p => p.Value)));
        }
    }
}
