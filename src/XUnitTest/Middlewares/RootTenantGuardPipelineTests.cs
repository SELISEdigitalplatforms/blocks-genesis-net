#pragma warning disable CA1707, CA2007 // same naming and await style as the middleware tests next to this file
using Blocks.Genesis;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using XUnitTest.RateLimit;

namespace XUnitTest.Middlewares;

/// <summary>
/// The guard inside the real <see cref="ApplicationConfigurations.ConfigureApiBranchMiddleware"/> pipeline, with real
/// MVC controllers (so class and action attributes reach the endpoint the way they do in a service) and the request
/// context built from the authenticated claims and the <c>x-blocks-key</c> header.
/// </summary>
[Collection("BlocksAuthStaticState")]
public class RootTenantGuardPipelineTests
{
    private const string RootTenant = "root-tenant";
    private const string ProjectTenant = "project-tenant";
    private const string AuthHeader = "X-Test-Auth";

    private const string PlainRootUser = "tenant_id=root-tenant;user_id=console-user";
    private const string RootMachine = "tenant_id=root-tenant;client_id=root-admin-client";
    private const string ImpersonatedRootMember = "tenant_id=root-tenant;user_id=root-member;impersonated=true";
    private const string ProjectUser = "tenant_id=project-tenant;user_id=project-user";

    [Theory]
    [InlineData(PlainRootUser, RootTenant)]
    [InlineData(RootMachine, RootTenant)]
    public async Task Enforce_RefusesRootTenantRequestsWith403(string identity, string blocksKey)
    {
        await using var host = await GuardHost.StartAsync("Enforce");

        var response = await host.GetAsync("/api/guard-test/data", identity, blocksKey);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("Forbidden: Root_Tenant_Token_Not_Allowed", await response.Content.ReadAsStringAsync());
        var warning = Assert.Single(host.GuardWarnings());
        Assert.Contains("Root tenant guard Refused: GET api/guard-test/data", warning);
        Assert.Contains(nameof(RootGuardDataTestController), warning);
    }

    [Theory]
    [InlineData(ImpersonatedRootMember, RootTenant)]
    [InlineData(ProjectUser, ProjectTenant)]
    [InlineData(ProjectUser, RootTenant)]
    public async Task Enforce_LetsOtherRequestsThrough(string identity, string blocksKey)
    {
        await using var host = await GuardHost.StartAsync("Enforce");

        var response = await host.GetAsync("/api/guard-test/data", identity, blocksKey);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("data", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.GuardWarnings());
    }

    [Theory]
    [InlineData("/api/guard-test/console")]                 // [RootConsoleApi] on the action
    [InlineData("/api/guard-test/console-controller/data")] // [RootConsoleApi] on an inherited base class
    [InlineData("/api/guard-test/public")]                  // [AllowAnonymous]
    public async Task Enforce_SkipsMarkedAndAnonymousEndpoints(string path)
    {
        await using var host = await GuardHost.StartAsync("Enforce");

        var response = await host.GetAsync(path, PlainRootUser, RootTenant);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.GuardWarnings());
    }

    [Fact]
    public async Task Enforce_SkipsUnauthenticatedAndUnroutedRequests()
    {
        await using var host = await GuardHost.StartAsync("Enforce");

        var anonymous = await host.GetAsync("/api/guard-test/data", identity: null, RootTenant);
        var unrouted = await host.GetAsync("/api/guard-test/missing", PlainRootUser, RootTenant);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unrouted.StatusCode);
        Assert.Empty(host.GuardWarnings());
    }

    [Theory]
    [InlineData("Audit")]
    [InlineData(null)]       // unset: the default
    [InlineData("Blocked")]  // invalid: falls back to the default
    public async Task Audit_LetsTheRequestThroughAndLogsOnce(string? mode)
    {
        await using var host = await GuardHost.StartAsync(mode);

        var response = await host.GetAsync("/api/guard-test/data", PlainRootUser, RootTenant);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("data", await response.Content.ReadAsStringAsync());
        var warning = Assert.Single(host.GuardWarnings());
        Assert.Contains("Root tenant guard Audited: GET api/guard-test/data", warning);
        Assert.Contains("Reason=PlainRootToken TenantId=root-tenant SubjectType=user SubjectId=console-user Impersonated=False", warning);
    }

    [Fact]
    public async Task Off_DoesNothing()
    {
        await using var host = await GuardHost.StartAsync("Off");

        var response = await host.GetAsync("/api/guard-test/data", PlainRootUser, RootTenant);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.GuardWarnings());
    }

    private sealed class GuardHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;
        private readonly CapturingLogger _logs;
        private readonly bool _originalTestMode;
        private readonly IHttpContextAccessor? _originalAccessor;

        private GuardHost(WebApplication app, CapturingLogger logs, bool originalTestMode, IHttpContextAccessor? originalAccessor)
        {
            _app = app;
            _client = app.GetTestClient();
            _logs = logs;
            _originalTestMode = originalTestMode;
            _originalAccessor = originalAccessor;
        }

        public static async Task<GuardHost> StartAsync(string? mode)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            var logs = new CapturingLoggerProvider();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(logs);

            var tenants = new Mock<ITenants>();
            tenants.Setup(t => t.GetTenantByID(RootTenant)).Returns(MakeTenant(RootTenant, isRootTenant: true));
            tenants.Setup(t => t.GetTenantByID(ProjectTenant)).Returns(MakeTenant(ProjectTenant, isRootTenant: false));

            builder.Services.AddSingleton(tenants.Object);
            builder.Services.AddSingleton(Mock.Of<ICryptoService>());
            builder.Services.AddSingleton(Mock.Of<IBlocksSecret>(s => s.DatabaseConnectionString == "mongodb://127.0.0.1:27017" && s.RootDatabaseName == "root-guard-pipeline"));
            builder.Services.AddHttpContextAccessor();
            builder.Services
                .AddControllers()
                .ConfigureApplicationPartManager(manager =>
                {
                    // Only this file's controllers, not every controller type in the test assembly.
                    manager.ApplicationParts.Clear();
                    manager.ApplicationParts.Add(new TestControllersPart(
                        typeof(RootGuardDataTestController),
                        typeof(RootGuardConsoleTestController)));
                });
            builder.Services
                .AddAuthentication("Test")
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
            builder.Services.AddAuthorization();

            // The same registration ConfigureServices performs, with the mode from a fake environment.
            builder.Services.AddRootTenantGuard(name => name == BlocksConstants.RootTenantGuardModeEnvironmentVariable ? mode : null);

            var app = builder.Build();
            app.UseRouting();
            ApplicationConfigurations.ConfigureApiBranchMiddleware(app);
            app.MapControllers();

            // The real context: built from the authenticated claims of this request, not a test value.
            var originalTestMode = BlocksContext.IsTestMode;
            var originalAccessor = BlocksHttpContextAccessor.Instance;
            BlocksContext.IsTestMode = false;
            BlocksContext.ClearContext();
            BlocksHttpContextAccessor.Instance = app.Services.GetRequiredService<IHttpContextAccessor>();

            await app.StartAsync();
            return new GuardHost(app, logs.Logger, originalTestMode, originalAccessor);
        }

        public Task<HttpResponseMessage> GetAsync(string path, string? identity, string blocksKey)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add(BlocksConstants.BlocksKey, blocksKey);
            if (identity is not null)
            {
                request.Headers.Add(AuthHeader, identity);
            }

            return _client.SendAsync(request);
        }

        // The per-request warnings only, not the startup line about an invalid mode.
        public List<string> GuardWarnings() => _logs.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains(" Reason=", StringComparison.Ordinal))
            .Select(e => e.Message)
            .ToList();

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            BlocksContext.IsTestMode = _originalTestMode;
            BlocksHttpContextAccessor.Instance = _originalAccessor;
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
        public override string Name => "RootTenantGuardTestControllers";

        public IEnumerable<TypeInfo> Types => types.Select(t => t.GetTypeInfo());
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

            var claims = raw.ToString()
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2))
                .Select(pair => new Claim(pair[0], pair[1]));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}

[ApiController]
[Authorize]
[Route("api/guard-test")]
public sealed class RootGuardDataTestController : ControllerBase
{
    [HttpGet("data")]
    public IActionResult Data() => Content("data");

    [HttpGet("console")]
    [RootConsoleApi]
    public IActionResult Console() => Content("console");

    [HttpGet("public")]
    [AllowAnonymous]
    public IActionResult Public() => Content("public");
}

[RootConsoleApi]
public abstract class RootGuardConsoleTestControllerBase : ControllerBase
{
}

[ApiController]
[Authorize]
[Route("api/guard-test/console-controller")]
public sealed class RootGuardConsoleTestController : RootGuardConsoleTestControllerBase
{
    [HttpGet("data")]
    public IActionResult Data() => Content("console data");
}
