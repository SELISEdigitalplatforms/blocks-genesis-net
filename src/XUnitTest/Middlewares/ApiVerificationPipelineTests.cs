#pragma warning disable CA1707, CA2007 // same naming and await style as the middleware tests next to this file
using Blocks.Genesis;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using XUnitTest.ApiVerificationChecks;
using XUnitTest.MemberAccessChecks;
using XUnitTest.TestDoubles;
using static XUnitTest.ApiVerificationChecks.FakeRuleReader;

namespace XUnitTest.Middlewares;

/// <summary>
/// The captcha and MFA check inside the real <see cref="ApplicationConfigurations.ConfigureApiBranchMiddleware"/>
/// pipeline, with real MVC controllers, the request context built from the authenticated claims, a replaced captcha
/// provider answer and the service's own MFA version (spec 6.4, 6.8, 7 and 12).
/// </summary>
[Collection("BlocksAuthStaticState")]
public class ApiVerificationPipelineTests
{
    internal const string RootTenant = "root-tenant";
    internal const string Environment = "t-prod";

    private const string User = "tenant_id=t-prod;user_id=u1";
    private const string ClientToken = "tenant_id=t-prod;client_id=project-client";
    private const string RootImpersonation = "tenant_id=t-prod;user_id=u1;impersonated=true;original_tenant_id=root-tenant";

    private static readonly Dictionary<string, string> GoodCaptcha = new() { [ApiVerificationConstants.CaptchaTokenHeader] = ApiVerificationKit.GoodCaptcha };

    private static readonly Dictionary<string, string> AllHeaders = new()
    {
        [ApiVerificationConstants.CaptchaTokenHeader] = ApiVerificationKit.GoodCaptcha,
        [ApiVerificationConstants.MfaIdHeader] = ApiVerificationKit.MfaId,
        [ApiVerificationConstants.MfaCodeHeader] = ApiVerificationKit.MfaCode,
    };

    // Example 1 and C1: 403 with everything the rule requires; one status request, no captcha call.
    [Fact]
    public async Task Example1_NoValues_403VerificationRequired_ExactBody()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, body: "{}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(
            "{\"Errors\":{\"Message\":\"Forbidden: Verification_Required\",\"Code\":\"verification_required\",\"RequiredChecks\":\"captcha, mfa\"},\"IsSuccess\":false}",
            await response.Content.ReadAsStringAsync());
        Assert.Equal(["mfa-status"], host.Mfa.Order);
        Assert.Empty(host.Provider.Requests);
        Assert.False(host.Probe.Ran);
    }

    // Example 2, H4 and H7: captcha header plus MFA values in the JSON body; captcha first, then MFA, then the API with the complete body.
    [Fact]
    public async Task Example2_CaptchaHeaderAndMfaInJsonBody_RunsWithCompleteBody()
    {
        await using var host = await AvHost.StartAsync();
        const string body = "{\"name\":\"x\",\"blocksMfaId\":\"c1\",\"blocksMfaCode\":\"012345\"}";

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, GoodCaptcha, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(body, host.Probe.Body);
        Assert.Equal(["captcha", "mfa-verify:c1:012345"], host.Order);
    }

    // Example 3 and C2: a wrong captcha is refused and blocks-iam is not contacted, so the code still works.
    [Fact]
    public async Task Example3_WrongCaptcha_403CaptchaInvalid_MfaNotContacted()
    {
        await using var host = await AvHost.StartAsync();
        var headers = new Dictionary<string, string>(AllHeaders) { [ApiVerificationConstants.CaptchaTokenHeader] = "wrong" };

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, headers);

        await AssertRefusal(response, HttpStatusCode.Forbidden, "captcha_invalid", "captcha, mfa");
        Assert.Single(host.Provider.Requests);
        Assert.DoesNotContain(host.Order, o => o.StartsWith("mfa", StringComparison.Ordinal));
        Assert.False(host.Probe.Ran);
    }

    // Example 4 and C6: a client credential token is refused without RequiredChecks; AllowBackground does not change that.
    [Theory]
    [InlineData("/api/av-test/delete")]
    [InlineData("/api/av-test/background")]
    public async Task Example4_TokenWithoutUser_403UserRequired(string path)
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, path, ClientToken + ";blocks_background=true", AllHeaders);

        await AssertRefusal(response, HttpStatusCode.Forbidden, "user_required", requiredChecks: null);
        Assert.Empty(host.Order);
    }

    // Example 4 with AllowUserless and H9: the API runs without a check.
    [Fact]
    public async Task H9_TokenWithoutUser_AllowUserless_RunsWithoutCheck()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/userless", ClientToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.Order);
    }

    // Example 5 and C4: no usable MFA method; nothing is verified.
    [Fact]
    public async Task Example5_UserWithoutMfa_403MfaSetupRequired()
    {
        await using var host = await AvHost.StartAsync();
        host.Mfa.Usable = false;

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User);

        await AssertRefusal(response, HttpStatusCode.Forbidden, "mfa_setup_required", "captcha, mfa");
        Assert.Equal(["mfa-status"], host.Order);
    }

    // Example 6, C11 and P6: the provider does not answer for 5 seconds; blocks-iam is not called and the API does not run.
    [Fact]
    public async Task Example6_ProviderSilentFor5Seconds_503_MfaNotCalled()
    {
        await using var host = await AvHost.StartAsync();
        var never = new TaskCompletionSource<HttpResponseMessage>();
        host.Provider.Respond = (_, ct) => never.Task.WaitAsync(ct);

        var call = host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, AllHeaders);
        await WaitUntil(() => host.Provider.Requests.Count == 1);
        host.Clock.Advance(TimeSpan.FromSeconds(5));
        var response = await call;

        await AssertRefusal(response, HttpStatusCode.ServiceUnavailable, "verification_unavailable", "captcha, mfa");
        Assert.DoesNotContain(host.Order, o => o.StartsWith("mfa", StringComparison.Ordinal));
        Assert.False(host.Probe.Ran);
    }

    // H3: a valid captcha header on a captcha-only rule.
    [Fact]
    public async Task H3_ValidCaptchaHeader_Runs()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User, GoodCaptcha);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(host.Provider.Requests);
        Assert.DoesNotContain(host.Order, o => o.StartsWith("mfa", StringComparison.Ordinal));
    }

    // C1 (row 9): only captcha required and missing; nothing is verified.
    [Fact]
    public async Task C1_CaptchaOnlyMissing_403_NoCall()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User);

        await AssertRefusal(response, HttpStatusCode.Forbidden, "verification_required", "captcha");
        Assert.Empty(host.Order);
    }

    // P4: an MFA-only rule with a missing code asks for the status once and verifies nothing.
    [Fact]
    public async Task P4_MfaOnlyCodeMissing_OneStatusRequest()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/mfa", User,
            new Dictionary<string, string> { [ApiVerificationConstants.MfaIdHeader] = "c1" });

        await AssertRefusal(response, HttpStatusCode.Forbidden, "verification_required", "mfa");
        Assert.Equal(["mfa-status"], host.Order);
    }

    // C3: blocks-iam answers invalid, setup_required or locked.
    [Theory]
    [InlineData(ApiVerificationMfaResult.Invalid, "mfa_invalid")]
    [InlineData(ApiVerificationMfaResult.SetupRequired, "mfa_setup_required")]
    [InlineData(ApiVerificationMfaResult.Locked, "mfa_locked")]
    public async Task C3_MfaAnswers_403WithMatchingCode(ApiVerificationMfaResult result, string code)
    {
        await using var host = await AvHost.StartAsync();
        host.Mfa.Result = result;

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, AllHeaders);

        await AssertRefusal(response, HttpStatusCode.Forbidden, code, "captcha, mfa");
        Assert.False(host.Probe.Ran);
    }

    // C11: an MFA failure or timeout is 503.
    [Fact]
    public async Task C11_MfaThrows_503()
    {
        await using var host = await AvHost.StartAsync();
        host.Mfa.Failure = new InvalidOperationException("iam down");

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, AllHeaders);

        await AssertRefusal(response, HttpStatusCode.ServiceUnavailable, "verification_unavailable", "captcha, mfa");
        Assert.Equal(1, host.Mfa.VerifyCalls);
    }

    [Fact]
    public async Task P6_MfaSilentFor5Seconds_503()
    {
        await using var host = await AvHost.StartAsync();
        host.Mfa.Gate = new TaskCompletionSource().Task;

        var call = host.SendAsync(HttpMethod.Post, "/api/av-test/mfa", User, AllHeaders);
        await WaitUntil(() => host.Mfa.VerifyCalls == 1);
        host.Clock.Advance(TimeSpan.FromSeconds(5));

        await AssertRefusal(await call, HttpStatusCode.ServiceUnavailable, "verification_unavailable", "mfa");
        Assert.False(host.Probe.Ran);
    }

    // H8: a root impersonation token on an API that needs sign-in.
    [Fact]
    public async Task H8_RootImpersonation_RunsWithoutCheck()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", RootImpersonation);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.Order);
    }

    // Root impersonation needs exactly "true" and an original tenant that is a known root tenant.
    [Theory]
    [InlineData("tenant_id=t-prod;user_id=u1;impersonated=true;original_tenant_id=t-other")]
    [InlineData("tenant_id=t-prod;user_id=u1;impersonated=true;original_tenant_id=unknown-tenant")]
    [InlineData("tenant_id=t-prod;user_id=u1;impersonated=True;original_tenant_id=root-tenant")]
    [InlineData("tenant_id=t-prod;user_id=u1;original_tenant_id=root-tenant")]
    [InlineData("tenant_id=t-prod;user_id=u1;impersonated=true")]
    public async Task NotRootImpersonation_IsChecked(string identity)
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", identity);

        await AssertRefusal(response, HttpStatusCode.Forbidden, "verification_required", "captcha, mfa");
    }

    // C8: a header, query or cookie value that claims impersonation or background work changes nothing.
    [Fact]
    public async Task C8_ClaimsOutsideTheToken_AreIgnored()
    {
        await using var host = await AvHost.StartAsync();
        var headers = new Dictionary<string, string>
        {
            ["impersonated"] = "true",
            ["original_tenant_id"] = RootTenant,
            ["blocks_background"] = "true",
            ["Cookie"] = "impersonated=true; blocks_background=true",
        };

        var response = await host.SendAsync(HttpMethod.Post,
            "/api/av-test/background?impersonated=true&original_tenant_id=root-tenant&blocks_background=true", User, headers,
            "{\"impersonated\":true,\"blocks_background\":\"true\"}");

        await AssertRefusal(response, HttpStatusCode.Forbidden, "verification_required", "captcha, mfa");
    }

    // H10: the background mark with AllowBackground.
    [Fact]
    public async Task H10_Background_AllowBackground_RunsWithoutCheck()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/background", User + ";blocks_background=true");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.Order);
    }

    // C7: the background mark without AllowBackground, also with valid values; AllowUserless does not change that.
    [Theory]
    [InlineData("/api/av-test/delete")]
    [InlineData("/api/av-test/userless")]
    public async Task C7_Background_NotAllowed_403EvenWithValues(string path)
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, path, User + ";blocks_background=true", AllHeaders);

        await AssertRefusal(response, HttpStatusCode.Forbidden, "background_not_allowed", requiredChecks: null);
        Assert.Empty(host.Order);
    }

    // The mark counts only with the exact value "true".
    [Theory]
    [InlineData("True")]
    [InlineData("1")]
    [InlineData("false")]
    public async Task Background_OtherValue_IsCheckedLikeAnyOther(string value)
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/background", User + ";blocks_background=" + value);

        await AssertRefusal(response, HttpStatusCode.Forbidden, "verification_required", "captcha, mfa");
    }

    // C9: after authentication accepted an outside provider's token, its impersonation and background claims exempt nothing.
    [Theory]
    [InlineData(RootImpersonation)]
    [InlineData(User + ";blocks_background=true")]
    public async Task C9_ThirdPartyToken_NeverExempt(string identity)
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/background", identity + ";" + AvHost.ThirdPartyMarker + "=yes");

        await AssertRefusal(response, HttpStatusCode.Forbidden, "verification_required", "captcha, mfa");
    }

    // C5: a public endpoint requires the captcha from every caller, also with a root impersonation token.
    [Theory]
    [InlineData(null)]
    [InlineData(RootImpersonation)]
    [InlineData(ClientToken + ";blocks_background=true")]
    public async Task C5_PublicEndpoint_CaptchaFromEveryCaller(string? identity)
    {
        await using var host = await AvHost.StartAsync();

        var refused = await host.SendAsync(HttpMethod.Post, "/api/av-test/public", identity);
        await AssertRefusal(refused, HttpStatusCode.Forbidden, "verification_required", "captcha");

        var passed = await host.SendAsync(HttpMethod.Post, "/api/av-test/public", identity, GoodCaptcha);
        Assert.Equal(HttpStatusCode.OK, passed.StatusCode);
        Assert.DoesNotContain(host.Order, o => o.StartsWith("mfa", StringComparison.Ordinal));
    }

    // Row 4 and A5: a public endpoint whose rule requires MFA is 503.
    [Fact]
    public async Task PublicEndpoint_RuleRequiresMfa_503()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/public-mfa", null, AllHeaders);

        await AssertRefusal(response, HttpStatusCode.ServiceUnavailable, "verification_unavailable", "captcha, mfa");
        Assert.Empty(host.Order);
    }

    // H14: one action that answers several verbs under one name is checked for every verb.
    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task H14_EveryVerbOfANamedAction_IsChecked(string method)
    {
        await using var host = await AvHost.StartAsync();

        var refused = await host.SendAsync(new HttpMethod(method), "/api/av-test/multi", User);
        await AssertRefusal(refused, HttpStatusCode.Forbidden, "verification_required", "captcha");

        var passed = await host.SendAsync(new HttpMethod(method), "/api/av-test/multi", User, GoodCaptcha);
        Assert.Equal(HttpStatusCode.OK, passed.StatusCode);
    }

    // Names are compared through KeyOf: the rule's spelling does not matter.
    [Fact]
    public async Task RuleName_LetterCase_DoesNotMatter()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/case", User);

        await AssertRefusal(response, HttpStatusCode.Forbidden, "verification_required", "captcha");
    }

    // H2 and C15: no rule for this service (a rule of another service has the same name) runs the API without requests.
    [Fact]
    public async Task H2_C15_NoRuleForThisService_Runs()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/norule", User);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.Order);
        Assert.Equal(1, host.Rules.Reads);
        Assert.Equal((Environment, ApiVerificationKit.Service), Assert.Single(host.Rules.Calls));
    }

    // C15: a rule of another environment is not applied.
    [Fact]
    public async Task C15_RuleOfAnotherEnvironment_NotApplied()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/other-env", User);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // P2: an endpoint without a name reads nothing, calls nothing and leaves the body alone.
    [Fact]
    public async Task P2_EndpointWithoutName_NoReadNoCall()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/unnamed", User, body: "{\"blocksCaptchaToken\":\"x\"}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"blocksCaptchaToken\":\"x\"}", host.Probe.Body);
        Assert.Equal(0, host.Rules.Reads);
        Assert.Empty(host.Order);
    }

    // H1 and P1: without AddApiVerification there is no middleware and no rule read.
    [Fact]
    public async Task H1_WithoutRegistration_NoCheckNoRead()
    {
        await using var host = await AvHost.StartAsync(register: false);

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, host.Rules.Reads);
        Assert.Empty(host.Order);
        Assert.Empty(host.Logs.WithId(8404));
    }

    [Fact]
    public async Task Registration_LogsTheServiceNameOnce()
    {
        await using var host = await AvHost.StartAsync();

        Assert.Contains("Service=av-test", Assert.Single(host.Logs.WithId(8404)).Message);
    }

    // H15: a service's own MFA version wins, also when it is registered before AddApiVerification; no HTTP call for MFA.
    [Fact]
    public async Task H15_OwnMfaRegisteredBefore_IsUsed()
    {
        await using var host = await AvHost.StartAsync(ownMfaBeforeRegistration: true);

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, AllHeaders);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, host.Mfa.VerifyCalls);
        Assert.DoesNotContain(HttpApiVerificationMfa.HttpClientName, host.ClientFactory.Names);
    }

    // The package's HTTP version without BLOCKS_IAM_BASE_URL: 503, and the API does not run.
    [Fact]
    public async Task HttpMfaVersion_WithoutIamAddress_503()
    {
        await using var host = await AvHost.StartAsync(ownMfa: false);

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/mfa", User, AllHeaders);

        await AssertRefusal(response, HttpStatusCode.ServiceUnavailable, "verification_unavailable", "mfa");
        Assert.Contains("Part=mfa Reason=", Assert.Single(host.Logs.WithId(8402)).Message);
    }

    // C13: the permission check refuses first and nothing is used up.
    [Fact]
    public async Task C13_PermissionRefusal_ComesFirst()
    {
        await using var host = await AvHost.StartAsync();

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/policy", User, AllHeaders);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(host.Order);
        Assert.Equal(0, host.Rules.Reads);
    }

    // C13: the member access check refuses first and nothing is used up.
    [Fact]
    public async Task C13_MemberAccessRefusal_ComesFirst()
    {
        await using var host = await AvHost.StartAsync(memberAccessMode: "Enforce");

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", "tenant_id=t-prod;user_id=nobody;impersonated=true", AllHeaders);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("Feature_Access_Denied", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Order);
    }

    // C10: without any copy of the rules, named endpoints answer 503 without RequiredChecks; unnamed endpoints run.
    [Fact]
    public async Task C10_RulesUnreadable_NamedOnly503()
    {
        await using var host = await AvHost.StartAsync();
        host.Rules.Failure = new TimeoutException("mongo");

        var named = await host.SendAsync(HttpMethod.Post, "/api/av-test/norule", User);
        await AssertRefusal(named, HttpStatusCode.ServiceUnavailable, "verification_unavailable", requiredChecks: null);

        var unnamed = await host.SendAsync(HttpMethod.Post, "/api/av-test/unnamed", User);
        Assert.Equal(HttpStatusCode.OK, unnamed.StatusCode);
    }

    // §6.5: a value over its length limit is invalid and is not sent on.
    [Fact]
    public async Task CaptchaTooLong_CaptchaInvalid_NotSent()
    {
        await using var host = await AvHost.StartAsync();
        var headers = new Dictionary<string, string> { [ApiVerificationConstants.CaptchaTokenHeader] = new string('a', 8193) };

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User, headers);

        await AssertRefusal(response, HttpStatusCode.Forbidden, "captcha_invalid", "captcha");
        Assert.Empty(host.Provider.Requests);
    }

    [Theory]
    [InlineData(257, 6)]
    [InlineData(2, 65)]
    public async Task MfaValueTooLong_MfaInvalid_NotSent(int idLength, int codeLength)
    {
        await using var host = await AvHost.StartAsync();
        var headers = new Dictionary<string, string>
        {
            [ApiVerificationConstants.MfaIdHeader] = new string('i', idLength),
            [ApiVerificationConstants.MfaCodeHeader] = new string('1', codeLength),
        };

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/mfa", User, headers);

        await AssertRefusal(response, HttpStatusCode.Forbidden, "mfa_invalid", "mfa");
        Assert.DoesNotContain(host.Order, o => o.StartsWith("mfa", StringComparison.Ordinal));
    }

    // P5: every protected call is verified again; nothing is remembered.
    [Fact]
    public async Task P5_RepeatedCall_VerifiedAgain()
    {
        await using var host = await AvHost.StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, AllHeaders)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, AllHeaders)).StatusCode);

        Assert.Equal(2, host.Provider.Requests.Count);
        Assert.Equal(2, host.Mfa.VerifyCalls);
        Assert.Equal(1, host.Rules.Reads);
    }

    // Row 2: no tenant known means the rules cannot be read.
    [Fact]
    public async Task NoTenant_503WithoutRequiredChecks()
    {
        var originalTestMode = BlocksContext.IsTestMode;
        BlocksContext.IsTestMode = true;
        BlocksContext.ClearContext();
        try
        {
            var reader = new FakeRuleReader();
            var cache = new ApiVerificationRuleCache(reader, ApiVerificationKit.Service, new ManualClock(), NullLogger.Instance);
            var captcha = new ApiVerificationCaptcha(new FakeCaptchaStore(), new FakeHttpClientFactory(new RecordingHandler()), new ManualClock());
            var nextRan = false;
            var middleware = new ApiVerificationMiddleware(_ => { nextRan = true; return Task.CompletedTask; }, cache, captcha,
                NullLogger<ApiVerificationMiddleware>.Instance, new ManualClock());
            var context = new DefaultHttpContext();
            context.Response.Body = new MemoryStream();
            context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new RouteNameMetadata("os.example.delete")), "named"));

            await middleware.InvokeAsync(context);

            Assert.False(nextRan);
            Assert.Equal(503, context.Response.StatusCode);
            Assert.Equal(0, reader.Reads);
        }
        finally
        {
            BlocksContext.IsTestMode = originalTestMode;
        }
    }

    internal static async Task AssertRefusal(HttpResponseMessage response, HttpStatusCode status, string code, string? requiredChecks)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var errors = document.RootElement.GetProperty("Errors");
        Assert.Equal(status == HttpStatusCode.Forbidden ? "Forbidden: Verification_Required" : "Service_Unavailable: Verification_Unavailable",
            errors.GetProperty("Message").GetString());
        Assert.Equal(code, errors.GetProperty("Code").GetString());
        if (requiredChecks is null)
        {
            Assert.False(errors.TryGetProperty("RequiredChecks", out _));
        }
        else
        {
            Assert.Equal(requiredChecks, errors.GetProperty("RequiredChecks").GetString());
        }

        Assert.False(document.RootElement.GetProperty("IsSuccess").GetBoolean());
    }

    internal static async Task WaitUntil(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(10, limit.Token);
        }
    }

    internal sealed class AvHost : IAsyncDisposable
    {
        public const string ThirdPartyMarker = "x-test-third-party";
        private const string AuthHeader = "X-Test-Auth";

        private readonly WebApplication _app;
        private readonly HttpClient _client;
        private readonly bool _originalTestMode;
        private readonly IHttpContextAccessor? _originalAccessor;

        private AvHost(WebApplication app, bool originalTestMode, IHttpContextAccessor? originalAccessor)
        {
            _app = app;
            _client = app.GetTestClient();
            _originalTestMode = originalTestMode;
            _originalAccessor = originalAccessor;
        }

        public FakeRuleReader Rules { get; private init; } = null!;

        public FakeMfa Mfa { get; private init; } = null!;

        public RecordingHandler Provider { get; private init; } = null!;

        public FakeHttpClientFactory ClientFactory { get; private init; } = null!;

        public RecordingLogger Logs { get; private init; } = null!;

        public ManualClock Clock { get; private init; } = null!;

        public CaptchaSecretState Secret { get; private init; } = null!;

        public AvProbe Probe => _app.Services.GetRequiredService<AvProbe>();

        /// <summary>Captcha provider calls and MFA calls in the order they happened.</summary>
        public List<string> Order => Mfa.Order;

        public static async Task<AvHost> StartAsync(
            bool register = true,
            bool ownMfa = true,
            bool ownMfaBeforeRegistration = false,
            string? memberAccessMode = null,
            Action<IServiceCollection>? configure = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            var logs = new RecordingLogger();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(new RecordingLoggerProvider(logs));

            var tenants = new Mock<ITenants>();
            tenants.Setup(t => t.GetTenantByID(RootTenant)).Returns(MakeTenant(RootTenant, isRootTenant: true));
            tenants.Setup(t => t.GetTenantByID(Environment)).Returns(MakeTenant(Environment, isRootTenant: false));
            tenants.Setup(t => t.GetTenantByID("t-other")).Returns(MakeTenant("t-other", isRootTenant: false));

            var clock = new ManualClock();
            var rules = new FakeRuleReader()
                .Set(Environment,
                    Rule("os.example.delete", captcha: true, mfa: true),
                    Rule("os.example.captcha", captcha: true),
                    Rule("os.example.mfa", mfa: true),
                    Rule("os.example.multi", captcha: true),
                    Rule("OS.Example.CASE", captcha: true),
                    Rule("os.example.public", captcha: true),
                    Rule("os.example.publicmfa", captcha: true, mfa: true),
                    Rule("os.example.userless", captcha: true, mfa: true, allowUserless: true),
                    Rule("os.example.background", captcha: true, mfa: true, allowBackground: true),
                    Rule("os.example.policy", captcha: true),
                    Rule("os.example.norule", captcha: true, mfa: true, service: "another-service"),
                    Rule("os.example.unnamed", captcha: true))
                .Set("t-other", Rule("os.example.otherenv", captcha: true, mfa: true));

            var order = new List<string>();
            var mfa = new FakeMfa { Order = order };
            var provider = new RecordingHandler();
            provider.Respond = async (request, ct) =>
            {
                lock (order) { order.Add("captcha"); }
                return await ApiVerificationKit.ProviderAnswer(request, ct);
            };
            var clientFactory = new FakeHttpClientFactory(provider);
            var captchaStore = new FakeCaptchaStore().AddRow("row-1", FakeCaptchaStore.Row());
            var secret = new CaptchaSecretState();
            var store = new Mock<IKeyValueStore>();

            builder.Services.AddSingleton(tenants.Object);
            builder.Services.AddSingleton(Mock.Of<ICryptoService>());
            builder.Services.AddSingleton(Mock.Of<IBlocksSecret>(s =>
                s.DatabaseConnectionString == "mongodb://127.0.0.1:27017" && s.RootDatabaseName == "api-verification-pipeline" && s.ServiceName == ApiVerificationKit.Service));
            builder.Services.AddSingleton(store.Object);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton<AvProbe>();
            builder.Services.AddSingleton<IApiVerificationRuleReader>(rules);
            builder.Services.AddSingleton(new ApiVerificationCaptcha(captchaStore, clientFactory, clock));
            builder.Services.AddSingleton(secret);
            builder.Services.AddSingleton<IMemberAccess>(new MemberAccessService(new FakeRowReader(), clock));
            builder.Services.AddHttpContextAccessor();

            if (ownMfa && ownMfaBeforeRegistration)
            {
                builder.Services.AddScoped<IApiVerificationMfa>(_ => mfa);
            }

            if (register)
            {
                builder.Services.AddApiVerification<FakeCaptchaSecret>();
            }

            if (ownMfa && !ownMfaBeforeRegistration)
            {
                builder.Services.AddScoped<IApiVerificationMfa>(_ => mfa);
            }

            configure?.Invoke(builder.Services);

            builder.Services
                .AddControllers()
                .ConfigureApplicationPartManager(manager =>
                {
                    manager.ApplicationParts.Clear();
                    manager.ApplicationParts.Add(new TestControllersPart(typeof(ApiVerificationTestController)));
                });
            builder.Services
                .AddAuthentication("Test")
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
            builder.Services.AddAuthorization(options => options.AddPolicy("Never", p => p.RequireAssertion(_ => false)));
            builder.Services.AddRootTenantGuard(_ => null);
            builder.Services.AddMemberAccess(name => name == BlocksConstants.MemberAccessModeEnvironmentVariable ? memberAccessMode : null);

            var app = builder.Build();
            app.UseRouting();
            ApplicationConfigurations.ConfigureApiBranchMiddleware(app);
            app.MapControllers();

            var originalTestMode = BlocksContext.IsTestMode;
            var originalAccessor = BlocksHttpContextAccessor.Instance;
            BlocksContext.IsTestMode = false;
            BlocksContext.ClearContext();
            BlocksHttpContextAccessor.Instance = app.Services.GetRequiredService<IHttpContextAccessor>();

            await app.StartAsync();
            clock.Advance(TimeSpan.Zero);
            return new AvHost(app, originalTestMode, originalAccessor)
            {
                Rules = rules,
                Mfa = mfa,
                Provider = provider,
                ClientFactory = clientFactory,
                Logs = logs,
                Clock = clock,
                Secret = secret,
            };
        }

        public Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string path,
            string? identity,
            IDictionary<string, string>? headers = null,
            string? body = null,
            string blocksKey = Environment,
            HttpContent? content = null)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Add(BlocksConstants.BlocksKey, blocksKey);
            if (identity is not null)
            {
                request.Headers.Add(AuthHeader, identity);
            }

            foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            if (content is not null)
            {
                request.Content = content;
            }
            else if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            return _client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            BlocksContext.IsTestMode = _originalTestMode;
            BlocksHttpContextAccessor.Instance = _originalAccessor;
        }

        private sealed class TestAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
        {
            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (!Request.Headers.TryGetValue(AuthHeader, out var raw))
                {
                    return Task.FromResult(AuthenticateResult.NoResult());
                }

                var pairs = raw.ToString()
                    .Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => part.Split('=', 2))
                    .ToList();
                if (pairs.Any(p => p[0] == ThirdPartyMarker))
                {
                    // What JwtBearerAuthenticationExtension notes when it accepts an outside provider's token.
                    JwtBearerAuthenticationExtension.MarkThirdPartyTokenAccepted(Context);
                }

                var claims = pairs.Where(p => p[0] != ThirdPartyMarker).Select(pair => new Claim(pair[0], pair[1]));
                var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
            }
        }
    }

    private static Blocks.Genesis.Tenant MakeTenant(string tenantId, bool isRootTenant) => new()
    {
        TenantId = tenantId,
        IsRootTenant = isRootTenant,
        DbConnectionString = "mongodb://127.0.0.1:27017",
        JwtTokenParameters = new JwtTokenParameters
        {
            Issuer = "issuer", Subject = "subject", Audiences = [],
            PublicCertificatePath = "path", PublicCertificatePassword = string.Empty,
            PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow
        }
    };

    private sealed class TestControllersPart(params Type[] types) : ApplicationPart, IApplicationPartTypeProvider
    {
        public override string Name => "ApiVerificationTestControllers";

        public IEnumerable<TypeInfo> Types => types.Select(t => t.GetTypeInfo());
    }
}

/// <summary>Records whether an endpoint of <see cref="ApiVerificationTestController"/> ran and the body it read.</summary>
public sealed class AvProbe
{
    public bool Ran { get; set; }

    public string? Body { get; set; }

    public Dictionary<string, string> Form { get; } = [];
}

[ApiController]
[Authorize]
[Route("api/av-test")]
public sealed class ApiVerificationTestController(AvProbe probe) : ControllerBase
{
    [HttpPost("delete", Name = "os.example.delete")]
    public Task<IActionResult> Delete() => RanWithBody();

    [HttpPost("captcha", Name = "os.example.captcha")]
    public Task<IActionResult> Captcha() => RanWithBody();

    [HttpPost("mfa", Name = "os.example.mfa")]
    public Task<IActionResult> Mfa() => RanWithBody();

    [AcceptVerbs("GET", "POST", "DELETE", Route = "multi", Name = "os.example.multi")]
    public Task<IActionResult> Multi() => RanWithBody();

    [HttpPost("case", Name = "os.example.case")]
    public Task<IActionResult> Case() => RanWithBody();

    [AllowAnonymous]
    [HttpPost("public", Name = "os.example.public")]
    public Task<IActionResult> Public() => RanWithBody();

    [AllowAnonymous]
    [HttpPost("public-mfa", Name = "os.example.publicmfa")]
    public Task<IActionResult> PublicMfa() => RanWithBody();

    [HttpPost("userless", Name = "os.example.userless")]
    public Task<IActionResult> Userless() => RanWithBody();

    [HttpPost("background", Name = "os.example.background")]
    public Task<IActionResult> Background() => RanWithBody();

    [Authorize(Policy = "Never")]
    [HttpPost("policy", Name = "os.example.policy")]
    public Task<IActionResult> Policy() => RanWithBody();

    [HttpPost("norule", Name = "os.example.norule")]
    public Task<IActionResult> NoRule() => RanWithBody();

    [HttpPost("other-env", Name = "os.example.otherenv")]
    public Task<IActionResult> OtherEnvironment() => RanWithBody();

    [HttpPost("unnamed")]
    public Task<IActionResult> Unnamed() => RanWithBody();

    [HttpPost("form", Name = "os.example.form")]
    public async Task<IActionResult> Form()
    {
        var form = await Request.ReadFormAsync();
        foreach (var (key, value) in form)
        {
            probe.Form[key] = value.ToString();
        }

        probe.Ran = true;
        return Content("form");
    }

    private async Task<IActionResult> RanWithBody()
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        probe.Body = await reader.ReadToEndAsync();
        probe.Ran = true;
        return Content("ran");
    }
}
