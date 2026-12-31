using Blocks.Genesis;
using Microsoft.AspNetCore.Http;
using Moq;
using System.Diagnostics;
using System.Text;

namespace XUnitTest.Middlewares;

[Collection("BlocksAuthStaticState")]
public class TenantValidationMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_ShouldReturn404_WhenTenantNotFoundByDomain()
    {
        var tenants = new Mock<ITenants>();
        var crypto = new Mock<ICryptoService>();
        tenants.Setup(t => t.GetTenantByApplicationDomain("unknown.local")).Returns((Blocks.Genesis.Tenant?)null);

        var middleware = new TenantValidationMiddleware(_ => Task.CompletedTask, tenants.Object, crypto.Object, Array.Empty<string>());
        var context = CreateHttpContext("unknown.local");

        using var activity = new Activity("tenant-validation").Start();
        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_ShouldReturn406_WhenOriginIsInvalid()
    {
        var tenants = new Mock<ITenants>();
        var crypto = new Mock<ICryptoService>();
        var tenant = CreateTenant("tenant-1", "app.local");

        tenants.Setup(t => t.GetTenantByID("tenant-1")).Returns(tenant);

        var middleware = new TenantValidationMiddleware(_ => Task.CompletedTask, tenants.Object, crypto.Object, Array.Empty<string>());
        var context = CreateHttpContext("app.local");
        context.Request.Headers[BlocksConstants.BlocksKey] = "tenant-1";
        context.Request.Headers.Origin = "::::invalid-origin::::";
        context.Request.Headers.Referer = "::::invalid-referer::::";

        using var activity = new Activity("tenant-validation").Start();
        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status406NotAcceptable, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_ShouldReturn403_WhenGrpcKeyDoesNotMatch()
    {
        var tenants = new Mock<ITenants>();
        var crypto = new Mock<ICryptoService>();
        var tenant = CreateTenant("tenant-1", "app.local");

        tenants.Setup(t => t.GetTenantByID("tenant-1")).Returns(tenant);
        crypto.Setup(c => c.Hash("tenant-1", null)).Returns("expected-hash");

        var middleware = new TenantValidationMiddleware(_ => Task.CompletedTask, tenants.Object, crypto.Object, Array.Empty<string>());
        var context = CreateHttpContext("app.local");
        context.Request.Headers[BlocksConstants.BlocksKey] = "tenant-1";
        context.Request.Headers[BlocksConstants.BlocksGrpcKey] = "wrong-hash";
        context.Request.ContentType = "application/grpc";

        using var activity = new Activity("tenant-validation").Start();
        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_ShouldCallNext_AndClearContext_OnSuccess()
    {
        var originalTestMode = BlocksContext.IsTestMode;
        try
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.ClearContext();

            var tenants = new Mock<ITenants>();
            var crypto = new Mock<ICryptoService>();
            var tenant = CreateTenant("tenant-1", "app.local");
            var nextCalled = false;

            tenants.Setup(t => t.GetTenantByID("tenant-1")).Returns(tenant);

            RequestDelegate next = async ctx =>
            {
                nextCalled = true;
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await ctx.Response.WriteAsync("ok");
            };

            var middleware = new TenantValidationMiddleware(next, tenants.Object, crypto.Object, Array.Empty<string>());
            var context = CreateHttpContext("app.local");
            context.Request.Headers[BlocksConstants.BlocksKey] = "tenant-1";

            using var activity = new Activity("tenant-validation").Start();
            await middleware.InvokeAsync(context);

            Assert.True(nextCalled);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            Assert.Null(BlocksContext.GetContext());
        }
        finally
        {
            BlocksContext.ClearContext();
            BlocksContext.IsTestMode = originalTestMode;
        }
    }

    [Fact]
    public async Task InvokeAsync_ShouldPreserveOriginalResponseStream_ForStreamingWrites()
    {
        var tenants = new Mock<ITenants>();
        var crypto = new Mock<ICryptoService>();
        var tenant = CreateTenant("tenant-1", "app.local");

        tenants.Setup(t => t.GetTenantByID("tenant-1")).Returns(tenant);

        RequestDelegate next = async ctx =>
        {
            await ctx.Response.WriteAsync("chunk-1");
            await ctx.Response.Body.FlushAsync();
            await ctx.Response.WriteAsync("chunk-2");
        };

        var middleware = new TenantValidationMiddleware(next, tenants.Object, crypto.Object, Array.Empty<string>());
        var context = CreateHttpContext("app.local");
        var originalStream = context.Response.Body;
        context.Request.Headers[BlocksConstants.BlocksKey] = "tenant-1";

        using var activity = new Activity("tenant-validation").Start();
        await middleware.InvokeAsync(context);

        Assert.Same(originalStream, context.Response.Body);

        originalStream.Position = 0;
        using var reader = new StreamReader(originalStream, Encoding.UTF8, leaveOpen: true);
        var responseBody = await reader.ReadToEndAsync();

        Assert.Equal("chunk-1chunk-2", responseBody);
    }

#pragma warning disable CA1707, CA2007 // same naming and await style as the tests around it
    // C16 of blocks-genesis-net#255: the captcha and MFA values never reach the trace, as headers or as query values.
    [Fact]
    public async Task InvokeAsync_RedactsApiVerificationValues_InTheTrace()
    {
        var originalTestMode = BlocksContext.IsTestMode;
        try
        {
            BlocksContext.IsTestMode = true;
            BlocksContext.ClearContext();

            var tenants = new Mock<ITenants>();
            tenants.Setup(t => t.GetTenantByID("tenant-1")).Returns(CreateTenant("tenant-1", "app.local"));
            var middleware = new TenantValidationMiddleware(_ => Task.CompletedTask, tenants.Object, new Mock<ICryptoService>().Object, Array.Empty<string>());
            var context = CreateHttpContext("app.local");
            context.Request.Headers[BlocksConstants.BlocksKey] = "tenant-1";
            context.Request.Headers[ApiVerificationConstants.CaptchaTokenHeader] = "captcha-value-1";
            context.Request.Headers[ApiVerificationConstants.MfaIdHeader] = "mfa-id-value-2";
            context.Request.Headers[ApiVerificationConstants.MfaCodeHeader] = "mfa-code-value-3";
            context.Request.QueryString = new QueryString("?blocksCaptchaToken=captcha-value-4&blocksMfaId=mfa-id-value-5&blocksMfaCode=mfa-code-value-6");

            using var activity = new Activity("tenant-validation").Start();
            await middleware.InvokeAsync(context);

            var headers = activity.GetTagItem("http.headers") as string;
            var query = activity.GetTagItem("http.query") as string;
            Assert.NotNull(headers);
            Assert.NotNull(query);
            foreach (var value in new[] { "captcha-value-1", "mfa-id-value-2", "mfa-code-value-3" })
            {
                Assert.DoesNotContain(value, headers, StringComparison.Ordinal);
            }

            foreach (var value in new[] { "captcha-value-4", "mfa-id-value-5", "mfa-code-value-6" })
            {
                Assert.DoesNotContain(value, query, StringComparison.Ordinal);
            }

            Assert.Contains("X-Blocks-Mfa-Code\":\"[REDACTED]", headers, StringComparison.Ordinal);
            Assert.Contains("blocksMfaCode\":\"[REDACTED]", query, StringComparison.Ordinal);
        }
        finally
        {
            BlocksContext.ClearContext();
            BlocksContext.IsTestMode = originalTestMode;
        }
    }

#pragma warning restore CA1707, CA2007

    private static DefaultHttpContext CreateHttpContext(string host)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/test";
        context.Response.Body = new MemoryStream();
        var endpoint = new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "TestController");
        context.SetEndpoint(endpoint);
        return context;
    }

    private static Blocks.Genesis.Tenant CreateTenant(string tenantId, string applicationDomain)
    {
        return new Blocks.Genesis.Tenant
        {
            TenantId = tenantId,
            Applications = [new Blocks.Genesis.Applications { Domain = applicationDomain }],
            DbConnectionString = "mongodb://localhost:27017",
            JwtTokenParameters = new JwtTokenParameters
            {
                Issuer = "issuer",
                Subject = "subject",
                Audiences = [],
                PublicCertificatePath = "path",
                PublicCertificatePassword = "password",
                PrivateCertificatePassword = "private",
                IssueDate = DateTime.UtcNow
            }
        };
    }
}