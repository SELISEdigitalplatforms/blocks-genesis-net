#pragma warning disable CA1707, CA2007 // same naming and await style as the other tests
using Blocks.Genesis;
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
}
