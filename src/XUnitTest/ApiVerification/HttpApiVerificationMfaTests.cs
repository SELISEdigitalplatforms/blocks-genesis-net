#pragma warning disable CA1707, CA2007 // same naming and await style as the other tests
using Blocks.Genesis;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using System.Net;

namespace XUnitTest.ApiVerificationChecks;

/// <summary>The HTTP version of the MFA check against blocks-iam (spec 6.7).</summary>
[Collection("IamBaseUrlEnvironment")]
public class HttpApiVerificationMfaTests
{
    private const string AccessToken = "header.payload.signature";
    private const string IamBase = "http://iam.internal/";

    private sealed class Setup
    {
        public RecordingHandler Handler { get; } = new();

        public DefaultHttpContext Context { get; } = new();

        public FakeHttpClientFactory Factory { get; }

        public HttpApiVerificationMfa Mfa { get; }

        public Setup(string? baseUrl = IamBase, string? token = AccessToken, string? tenantId = "t-prod")
        {
            Factory = new FakeHttpClientFactory(Handler);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(baseUrl is null ? [] : [new KeyValuePair<string, string?>(DelegationConstants.IamBaseUrlKey, baseUrl)])
                .Build();
            if (token is not null)
            {
                JwtBearerAuthenticationExtension.SetRequestAccessToken(Context, token);
            }

            if (tenantId is not null)
            {
                JwtBearerAuthenticationExtension.SetRequestTenantId(Context, tenantId);
            }

            Mfa = new HttpApiVerificationMfa(Factory, new HttpContextAccessor { HttpContext = Context }, configuration);
        }

        public void Answer(HttpStatusCode status, string body) =>
            Handler.Respond = (_, _) => Task.FromResult(RecordingHandler.Json(status, body));
    }

    // Status: address, bearer token, x-blocks-key; no cookie and no other caller header.
    [Fact]
    public async Task Status_AddressAndHeaders()
    {
        var setup = new Setup();
        setup.Context.Request.Headers["Cookie"] = "session=abc";
        setup.Context.Request.Headers["X-Other"] = "other";
        setup.Context.Request.Headers[ApiVerificationConstants.MfaCodeHeader] = "012345";
        setup.Answer(HttpStatusCode.OK, "{\"usable\":true}");

        Assert.True(await setup.Mfa.GetStatusAsync(CancellationToken.None));

        var request = Assert.Single(setup.Handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("http://iam.internal/api/mfa/api-verification/status", request.Uri.ToString());
        Assert.Equal("Bearer " + AccessToken, request.Headers["Authorization"]);
        Assert.Equal("t-prod", request.Headers["x-blocks-key"]);
        Assert.False(request.Headers.ContainsKey("Cookie"));
        Assert.False(request.Headers.ContainsKey("X-Other"));
        Assert.False(request.Headers.ContainsKey("x-blocks-idp"));
        Assert.False(request.Headers.ContainsKey(ApiVerificationConstants.MfaCodeHeader));
        Assert.Equal([HttpApiVerificationMfa.HttpClientName], setup.Factory.Names);
    }

    [Theory]
    [InlineData("{\"usable\":false}", false)]
    [InlineData("{\"usable\":true}", true)]
    public async Task Status_Answers(string body, bool expected)
    {
        var setup = new Setup();
        setup.Answer(HttpStatusCode.OK, body);

        Assert.Equal(expected, await setup.Mfa.GetStatusAsync(CancellationToken.None));
    }

    // H13: a token that came in a cookie (stored by authentication) is forwarded as bearer; the cookie is not.
    [Fact]
    public async Task CookieToken_ForwardedAsBearer()
    {
        var setup = new Setup(token: "cookie.token.value");
        setup.Context.Request.Headers["Cookie"] = "app.example.com=cookie.token.value";
        setup.Answer(HttpStatusCode.OK, "{\"usable\":true}");

        await setup.Mfa.GetStatusAsync(CancellationToken.None);

        var request = Assert.Single(setup.Handler.Requests);
        Assert.Equal("Bearer cookie.token.value", request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey("Cookie"));
    }

    // x-blocks-idp is forwarded when the caller sent it.
    [Fact]
    public async Task IdpHeader_Forwarded()
    {
        var setup = new Setup();
        setup.Context.Request.Headers["x-blocks-idp"] = "provider-a";
        setup.Answer(HttpStatusCode.OK, "{\"usable\":true}");

        await setup.Mfa.GetStatusAsync(CancellationToken.None);

        Assert.Equal("provider-a", Assert.Single(setup.Handler.Requests).Headers["x-blocks-idp"]);
    }

    // Verify: address and JSON body; every result.
    [Theory]
    [InlineData("valid", ApiVerificationMfaResult.Valid)]
    [InlineData("invalid", ApiVerificationMfaResult.Invalid)]
    [InlineData("setup_required", ApiVerificationMfaResult.SetupRequired)]
    [InlineData("locked", ApiVerificationMfaResult.Locked)]
    public async Task Verify_EveryResult(string answer, ApiVerificationMfaResult expected)
    {
        var setup = new Setup(baseUrl: "http://iam.internal");
        setup.Answer(HttpStatusCode.OK, "{\"result\":\"" + answer + "\"}");

        Assert.Equal(expected, await setup.Mfa.VerifyAsync("c1", "012345", CancellationToken.None));

        var request = Assert.Single(setup.Handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://iam.internal/api/mfa/api-verification/verify", request.Uri.ToString());
        Assert.Equal("application/json", request.ContentType);
        Assert.Equal("{\"mfaId\":\"c1\",\"code\":\"012345\"}", request.Body);
        Assert.Equal("Bearer " + AccessToken, request.Headers["Authorization"]);
    }

    // C11: other statuses, a redirect and a wrong body are unavailable; nothing is repeated (C12).
    [Theory]
    [InlineData(HttpStatusCode.Created, "{\"result\":\"valid\"}")]
    [InlineData(HttpStatusCode.Found, "{\"result\":\"valid\"}")]
    [InlineData(HttpStatusCode.Unauthorized, "{\"result\":\"valid\"}")]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.OK, "{\"result\":\"VALID\"}")]
    [InlineData(HttpStatusCode.OK, "{\"result\":true}")]
    [InlineData(HttpStatusCode.OK, "{\"usable\":true}")]
    [InlineData(HttpStatusCode.OK, "[\"valid\"]")]
    [InlineData(HttpStatusCode.OK, "valid")]
    public async Task Verify_WrongAnswer_Unavailable_NotRepeated(HttpStatusCode status, string body)
    {
        var setup = new Setup();
        setup.Answer(status, body);

        await Assert.ThrowsAsync<ApiVerificationUnavailableException>(() => setup.Mfa.VerifyAsync("c1", "012345", CancellationToken.None));
        Assert.Single(setup.Handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"usable\":\"true\"}")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.NoContent, "")]
    public async Task Status_WrongAnswer_Unavailable(HttpStatusCode status, string body)
    {
        var setup = new Setup();
        setup.Answer(status, body);

        await Assert.ThrowsAsync<ApiVerificationUnavailableException>(() => setup.Mfa.GetStatusAsync(CancellationToken.None));
    }

    // A connection error is thrown once (the middleware answers 503) and not repeated.
    [Fact]
    public async Task ConnectionError_NotRepeated()
    {
        var setup = new Setup();
        setup.Handler.Respond = (_, _) => throw new HttpRequestException("refused");

        await Assert.ThrowsAsync<HttpRequestException>(() => setup.Mfa.VerifyAsync("c1", "012345", CancellationToken.None));
        Assert.Single(setup.Handler.Requests);
    }

    // The middleware's 5-second limit reaches the request through the token.
    [Fact]
    public async Task Timeout_CancelsTheRequest()
    {
        var setup = new Setup();
        setup.Handler.Respond = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return RecordingHandler.Json(HttpStatusCode.OK, "{}");
        };
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.Mfa.GetStatusAsync(limit.Token));
    }

    // No address, no token or no validated tenant: unavailable without a request.
    [Theory]
    [InlineData(null, AccessToken, "t-prod", "no_iam_address")]
    [InlineData(IamBase, null, "t-prod", "no_access_token")]
    [InlineData(IamBase, AccessToken, null, "no_tenant")]
    public async Task MissingSetting_UnavailableWithoutRequest(string? baseUrl, string? token, string? tenantId, string reason)
    {
        var previous = Environment.GetEnvironmentVariable(DelegationConstants.IamBaseUrlKey);
        Environment.SetEnvironmentVariable(DelegationConstants.IamBaseUrlKey, null);
        try
        {
            var setup = new Setup(baseUrl, token, tenantId);

            var ex = await Assert.ThrowsAsync<ApiVerificationUnavailableException>(() => setup.Mfa.GetStatusAsync(CancellationToken.None));
            Assert.Equal(reason, ex.Reason);
            Assert.Empty(setup.Handler.Requests);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DelegationConstants.IamBaseUrlKey, previous);
        }
    }

    // BLOCKS_IAM_BASE_URL is found in the same places as for delegation: environment, FrontendRuntime, root.
    [Fact]
    public async Task BaseUrl_FromFrontendRuntimeSection()
    {
        var handler = new RecordingHandler { Respond = (_, _) => Task.FromResult(RecordingHandler.Json(HttpStatusCode.OK, "{\"usable\":true}")) };
        var context = new DefaultHttpContext();
        JwtBearerAuthenticationExtension.SetRequestAccessToken(context, AccessToken);
        JwtBearerAuthenticationExtension.SetRequestTenantId(context, "t-prod");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>("FrontendRuntime:" + DelegationConstants.IamBaseUrlKey, "http://runtime.internal")])
            .Build();
        var mfa = new HttpApiVerificationMfa(new FakeHttpClientFactory(handler), new HttpContextAccessor { HttpContext = context }, configuration);

        var previous = Environment.GetEnvironmentVariable(DelegationConstants.IamBaseUrlKey);
        Environment.SetEnvironmentVariable(DelegationConstants.IamBaseUrlKey, null);
        try
        {
            await mfa.GetStatusAsync(CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DelegationConstants.IamBaseUrlKey, previous);
        }

        Assert.StartsWith("http://runtime.internal/api/mfa/", Assert.Single(handler.Requests).Uri.ToString());
    }

    // No request: unavailable.
    [Fact]
    public async Task NoHttpContext_Unavailable()
    {
        var mfa = new HttpApiVerificationMfa(new FakeHttpClientFactory(new RecordingHandler()), new HttpContextAccessor());

        Assert.Equal("no_request", (await Assert.ThrowsAsync<ApiVerificationUnavailableException>(() => mfa.GetStatusAsync(CancellationToken.None))).Reason);
    }

    // The registered named clients follow no redirect.
    [Theory]
    [InlineData(HttpApiVerificationMfa.HttpClientName)]
    [InlineData(ApiVerificationCaptcha.HttpClientName)]
    public void NamedClients_FollowNoRedirect(string name)
    {
        var services = new ServiceCollection();
        services.AddApiVerification<FakeCaptchaSecret>();
        using var provider = services.BuildServiceProvider();

        HttpMessageHandler? handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler;
        }

        Assert.False(Assert.IsType<SocketsHttpHandler>(handler).AllowAutoRedirect);
    }

    // Registration: the captcha secret source and the HTTP MFA version are scoped.
    [Fact]
    public void Registration_ScopedServices()
    {
        var services = new ServiceCollection();
        services.AddApiVerification<FakeCaptchaSecret>();

        Assert.Equal(ServiceLifetime.Scoped, services.Single(d => d.ServiceType == typeof(IApiVerificationCaptchaSecret)).Lifetime);
        var mfa = services.Single(d => d.ServiceType == typeof(IApiVerificationMfa));
        Assert.Equal(ServiceLifetime.Scoped, mfa.Lifetime);
        Assert.Equal(typeof(HttpApiVerificationMfa), mfa.ImplementationType);
    }

    [Fact]
    public void UnavailableException_StandardConstructors()
    {
        Assert.Equal("error", new ApiVerificationUnavailableException().Reason);
        var inner = new InvalidOperationException("x");
        var ex = new ApiVerificationUnavailableException("message", inner);
        Assert.Equal("error", ex.Reason);
        Assert.Same(inner, ex.InnerException);
    }
}
