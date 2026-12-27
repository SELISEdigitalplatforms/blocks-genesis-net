#pragma warning disable CA1707, CA2007 // same naming and await style as the middleware tests next to this file
using Blocks.Genesis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Moq;
using StackExchange.Redis;
using System.Reflection;
using System.Text;
using XUnitTest.TestDoubles;

namespace XUnitTest.Middlewares;

[Collection("BlocksAuthStaticState")]
public class RootTenantGuardMiddlewareTests : IDisposable
{
    private const string RootTenant = "root-tenant";
    private const string OtherRootTenant = "root-tenant-2";
    private const string ProjectTenant = "project-tenant";
    private const string GoneTenant = "deleted-tenant";
    private const string RouteTemplate = "api/Secrets/Gets/{id}";
    private const string EndpointName = "Sample.SecretsController.Gets (Sample)";

    private readonly bool _originalTestMode;

    public RootTenantGuardMiddlewareTests()
    {
        _originalTestMode = BlocksContext.IsTestMode;
        BlocksContext.IsTestMode = true;
        BlocksContext.ClearContext();
    }

    public void Dispose()
    {
        BlocksContext.ClearContext();
        BlocksContext.IsTestMode = _originalTestMode;
        GC.SuppressFinalize(this);
    }

    // ---- not the root tenant ----

    [Theory]
    [InlineData(RootTenantGuardMode.Audit, ProjectTenant, false)]
    [InlineData(RootTenantGuardMode.Enforce, ProjectTenant, false)]
    [InlineData(RootTenantGuardMode.Enforce, RootTenant, false)]
    [InlineData(RootTenantGuardMode.Enforce, RootTenant, true)]
    public async Task NonRootTokenTenant_IsNotTouched(RootTenantGuardMode mode, string requestTenant, bool impersonated)
    {
        // Decided on the token's tenant only: a project token sent with root's key is not the guard's business.
        SetToken(ProjectTenant, requestTenant, impersonated: impersonated);

        var run = await RunAsync(mode, ApiEndpoint());

        AssertPassedSilently(run);
    }

    // ---- a tenant the lookup does not find fails closed ----

    [Theory]
    [InlineData(RootTenantGuardMode.Audit)]
    [InlineData(RootTenantGuardMode.Enforce)]
    public async Task TokenTenantNotFound_FailsClosed(RootTenantGuardMode mode)
    {
        // GetTenantByID answers null, not an error, when its database cannot be read and the tenant is not cached (or
        // when the tenant is disabled or gone), so a missing tenant may be the root tenant.
        SetToken("deleted-tenant", "deleted-tenant");

        var run = await RunAsync(mode, ApiEndpoint());

        AssertViolation(run, mode, "TenantNotFound");
    }

    [Fact]
    public async Task ImpersonatedIntoRoot_WithRequestTenantNotFound_FailsClosed()
    {
        SetToken(RootTenant, "deleted-tenant", impersonated: true);

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint());

        AssertRefused(run, "TenantNotFound");
    }

    [Theory]
    [InlineData(RootTenant)]
    [InlineData(ProjectTenant)]
    public async Task DatabaseDown_WithNothingCached_FailsClosed_WithTheRealTenantLookup(string tokenTenant)
    {
        // The real lookup, not a stub: its database read throws and nothing is cached (a pod that has just started),
        // so it logs the error and answers null. The guard must not read that as "not root".
        SetToken(tokenTenant, tokenTenant);
        var tenants = TenantsWithDatabaseDown();

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint(), tenants);

        AssertRefused(run, "TenantNotFound");
    }

    // ---- a root token that is not an impersonation ----

    [Fact]
    public async Task PlainRootUserToken_InAudit_CallsNextAndLogsOneWarning()
    {
        SetToken(RootTenant, RootTenant, userId: "console-user");

        var run = await RunAsync(RootTenantGuardMode.Audit, ApiEndpoint());

        Assert.True(run.NextCalled);
        Assert.Equal(StatusCodes.Status200OK, run.Context.Response.StatusCode);
        var entry = Assert.Single(run.Logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(entry.State, kv => kv.Key == "Reason" && Equals(kv.Value, RootTenantGuardViolation.PlainRootToken));
        Assert.Contains("Root tenant guard Audited: GET " + RouteTemplate + " (" + EndpointName + ")", entry.Message);
        Assert.Contains("Reason=PlainRootToken", entry.Message);
        Assert.Contains("TenantId=" + RootTenant, entry.Message);
        Assert.Contains("SubjectType=user SubjectId=console-user", entry.Message);
        Assert.Contains("Impersonated=False", entry.Message);
    }

    [Fact]
    public async Task PlainRootUserToken_InEnforce_Writes403AndDoesNotCallNext()
    {
        SetToken(RootTenant, RootTenant);

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint());

        Assert.False(run.NextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, run.Context.Response.StatusCode);
        var body = ReadBody(run.Context);
        Assert.Contains("\"IsSuccess\":false", body);
        Assert.Contains("Forbidden: Root_Tenant_Token_Not_Allowed", body);
        var entry = Assert.Single(run.Logger.Entries);
        Assert.Contains("Root tenant guard Refused:", entry.Message);
        Assert.Contains("Reason=PlainRootToken", entry.Message);
    }

    [Fact]
    public async Task PlainRootToken_WithoutRequestTenant_IsAPlainRootToken()
    {
        SetToken(RootTenant, string.Empty);

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint());

        AssertRefused(run, "PlainRootToken");
    }

    [Theory]
    [InlineData(RootTenantGuardMode.Audit)]
    [InlineData(RootTenantGuardMode.Enforce)]
    public async Task RootMachineToken_IsTreatedLikeAConsoleToken(RootTenantGuardMode mode)
    {
        // client_credentials: a client id and no user id.
        SetToken(RootTenant, RootTenant, userId: null, clientId: "root-admin-client");

        var run = await RunAsync(mode, ApiEndpoint());

        AssertViolation(run, mode, "PlainRootToken");
        Assert.Contains("SubjectType=client SubjectId=root-admin-client", Assert.Single(run.Logger.Entries).Message);
    }

    [Fact]
    public async Task RootTokenWithoutUserOrClient_LogsNoSubject()
    {
        SetToken(RootTenant, RootTenant, userId: null);

        var run = await RunAsync(RootTenantGuardMode.Audit, ApiEndpoint());

        Assert.Contains("SubjectType=- SubjectId=-", Assert.Single(run.Logger.Entries).Message);
    }

    [Theory]
    [InlineData(RootTenantGuardMode.Audit)]
    [InlineData(RootTenantGuardMode.Enforce)]
    public async Task RootTokenSentWithAnotherTenantsKey_IsAViolation(RootTenantGuardMode mode)
    {
        // The data layer follows the token's tenant, so this request still acts on root.
        SetToken(RootTenant, ProjectTenant);

        var run = await RunAsync(mode, ApiEndpoint());

        AssertViolation(run, mode, "CrossTenantRootToken");
    }

    // ---- an impersonation into root ----

    [Theory]
    [InlineData(RootTenantGuardMode.Audit)]
    [InlineData(RootTenantGuardMode.Enforce)]
    public async Task ImpersonatedIntoRoot_WithRootRequestTenant_IsAllowed(RootTenantGuardMode mode)
    {
        SetToken(RootTenant, RootTenant, impersonated: true);

        var run = await RunAsync(mode, ApiEndpoint());

        AssertPassedSilently(run);
    }

    [Fact]
    public async Task ImpersonatedIntoRoot_WithAnotherRootRequestTenant_IsAllowed()
    {
        SetToken(RootTenant, OtherRootTenant, impersonated: true);

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint());

        AssertPassedSilently(run);
    }

    [Theory]
    [InlineData(RootTenantGuardMode.Audit)]
    [InlineData(RootTenantGuardMode.Enforce)]
    public async Task ImpersonatedIntoRoot_WithNonRootRequestTenant_IsAViolation(RootTenantGuardMode mode)
    {
        SetToken(RootTenant, ProjectTenant, impersonated: true);

        var run = await RunAsync(mode, ApiEndpoint());

        AssertViolation(run, mode, "RequestTenantNotRoot");
        Assert.Contains("Impersonated=True", Assert.Single(run.Logger.Entries).Message);
    }

    [Fact]
    public async Task ImpersonatedIntoRoot_WithoutRequestTenant_IsAViolation()
    {
        SetToken(RootTenant, string.Empty, impersonated: true);

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint());

        AssertRefused(run, "RequestTenantNotRoot");
    }

    // ---- lookup failures fail closed ----

    [Theory]
    [InlineData(RootTenantGuardMode.Audit)]
    [InlineData(RootTenantGuardMode.Enforce)]
    public async Task TokenTenantLookupFailure_FailsClosed(RootTenantGuardMode mode)
    {
        SetToken(RootTenant, RootTenant, impersonated: true);
        var tenants = CreateTenants();
        tenants.Setup(t => t.GetTenantByID(RootTenant)).Throws(new TimeoutException("tenant store timed out"));

        var run = await RunAsync(mode, ApiEndpoint(), tenants);

        AssertViolation(run, mode, "TenantLookupFailed");
        Assert.DoesNotContain("timed out", Assert.Single(run.Logger.Entries).Message);
    }

    [Fact]
    public async Task RequestTenantLookupFailure_FailsClosed()
    {
        SetToken(RootTenant, ProjectTenant, impersonated: true);
        var tenants = CreateTenants();
        tenants.Setup(t => t.GetTenantByID(ProjectTenant)).Throws(new InvalidOperationException("lookup failed"));

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint(), tenants);

        AssertRefused(run, "TenantLookupFailed");
    }

    // ---- skipped requests ----

    [Theory]
    [InlineData(RootTenantGuardMode.Audit)]
    [InlineData(RootTenantGuardMode.Enforce)]
    public async Task AllowAnonymousEndpoint_IsSkipped(RootTenantGuardMode mode)
    {
        SetToken(RootTenant, RootTenant);

        var run = await RunAsync(mode, ApiEndpoint(new AllowAnonymousAttribute()));

        AssertPassedSilently(run);
        run.Tenants.Verify(t => t.GetTenantByID(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(RootTenantGuardMode.Audit)]
    [InlineData(RootTenantGuardMode.Enforce)]
    public async Task RootConsoleApiEndpoint_IsSkipped(RootTenantGuardMode mode)
    {
        SetToken(RootTenant, RootTenant, userId: null, clientId: "root-admin-client");

        var run = await RunAsync(mode, ApiEndpoint(new RootConsoleApiAttribute()));

        AssertPassedSilently(run);
        run.Tenants.Verify(t => t.GetTenantByID(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task RequestWithoutEndpoint_IsSkipped()
    {
        SetToken(RootTenant, RootTenant);

        var run = await RunAsync(RootTenantGuardMode.Enforce, endpoint: null);

        AssertPassedSilently(run);
        run.Tenants.Verify(t => t.GetTenantByID(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task UnauthenticatedRequest_IsSkipped()
    {
        SetToken(RootTenant, RootTenant, isAuthenticated: false);

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint());

        AssertPassedSilently(run);
        run.Tenants.Verify(t => t.GetTenantByID(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task RequestWithoutContext_IsSkipped()
    {
        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint());

        AssertPassedSilently(run);
    }

    [Fact]
    public async Task OffMode_DoesNothing()
    {
        SetToken(RootTenant, RootTenant);

        var run = await RunAsync(RootTenantGuardMode.Off, ApiEndpoint());

        AssertPassedSilently(run);
        run.Tenants.Verify(t => t.GetTenantByID(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task EndpointWithoutRoutePattern_LogsItsDisplayName()
    {
        SetToken(RootTenant, RootTenant);
        var endpoint = new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, displayName: null);

        var run = await RunAsync(RootTenantGuardMode.Audit, endpoint);

        Assert.Contains("Audited: GET - (-)", Assert.Single(run.Logger.Entries).Message);
    }

    // ---- leaving an environment that is gone ----

    [Theory]
    [InlineData(RootTenantGuardMode.Audit)]
    [InlineData(RootTenantGuardMode.Enforce)]
    public async Task ExitEndpoint_SessionWhoseEnvironmentIsGone_GoesOn(RootTenantGuardMode mode)
    {
        SetToken(GoneTenant, RootTenant, impersonated: true);

        var run = await RunAsync(mode, ApiEndpoint(new EnvironmentExitApiAttribute()));

        AssertPassedSilently(run);
    }

    [Theory]
    [InlineData(RootTenantGuardMode.Audit)]
    [InlineData(RootTenantGuardMode.Enforce)]
    public async Task OtherEndpoint_SessionWhoseEnvironmentIsGone_IsStillAViolation(RootTenantGuardMode mode)
    {
        SetToken(GoneTenant, RootTenant, impersonated: true);

        var run = await RunAsync(mode, ApiEndpoint());

        AssertViolation(run, mode, "TenantNotFound");
    }

    // The attribute opens nothing else: every other refusal stays on a marked endpoint.
    [Theory]
    [InlineData(GoneTenant, RootTenant, false, "TenantNotFound")]         // not an environment session
    [InlineData(GoneTenant, GoneTenant, true, "TenantNotFound")]          // the root tenant is not found: it may be the database
    [InlineData(GoneTenant, "", true, "TenantNotFound")]                  // no request tenant
    [InlineData(GoneTenant, ProjectTenant, true, "TenantNotFound")]       // the request tenant is not root
    [InlineData(RootTenant, RootTenant, false, "PlainRootToken")]
    [InlineData(RootTenant, "", false, "PlainRootToken")]
    [InlineData(RootTenant, ProjectTenant, false, "CrossTenantRootToken")]
    [InlineData(RootTenant, ProjectTenant, true, "RequestTenantNotRoot")]
    [InlineData(RootTenant, "", true, "RequestTenantNotRoot")]
    [InlineData(RootTenant, GoneTenant, true, "TenantNotFound")]
    public async Task ExitEndpoint_EveryOtherViolationStays(string tokenTenant, string requestTenant, bool impersonated, string reason)
    {
        SetToken(tokenTenant, requestTenant, impersonated: impersonated);

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint(new EnvironmentExitApiAttribute()));

        AssertRefused(run, reason);
    }

    [Fact]
    public async Task ExitEndpoint_RootMachineToken_IsStillRefused()
    {
        SetToken(RootTenant, RootTenant, userId: null, clientId: "root-admin-client");

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint(new EnvironmentExitApiAttribute()));

        AssertRefused(run, "PlainRootToken");
    }

    [Theory]
    [InlineData(GoneTenant, "TenantLookupFailed")] // the session's own tenant
    [InlineData(RootTenant, "TenantNotFound")]     // the request's tenant
    public async Task ExitEndpoint_LookupThatThrows_FailsClosed(string throwingTenant, string reason)
    {
        SetToken(GoneTenant, RootTenant, impersonated: true);
        var tenants = CreateTenants();
        tenants.Setup(t => t.GetTenantByID(throwingTenant)).Throws(new TimeoutException("tenant store timed out"));

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint(new EnvironmentExitApiAttribute()), tenants);

        AssertRefused(run, reason);
    }

    [Theory]
    [InlineData(RootTenant)]
    [InlineData(ProjectTenant)]
    public async Task ExitEndpoint_DatabaseDown_WithNothingCached_FailsClosed_WithTheRealTenantLookup(string tokenTenant)
    {
        SetToken(tokenTenant, RootTenant, impersonated: true);

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint(new EnvironmentExitApiAttribute()), TenantsWithDatabaseDown());

        AssertRefused(run, "TenantNotFound");
    }

    [Fact]
    public async Task ExitEndpoint_DatabaseBackBetweenTheTwoLookups_IsStillRefusedForTheSameTenant()
    {
        // The first lookup of the root tenant misses, the second finds it: the token's tenant is root after all.
        SetToken(RootTenant, RootTenant, impersonated: true);
        var tenants = CreateTenants();
        tenants.SetupSequence(t => t.GetTenantByID(RootTenant))
            .Returns((Blocks.Genesis.Tenant?)null)
            .Returns(MakeTenant(RootTenant, isRootTenant: true));

        var run = await RunAsync(RootTenantGuardMode.Enforce, ApiEndpoint(new EnvironmentExitApiAttribute()), tenants);

        AssertRefused(run, "TenantNotFound");
    }

    [Fact]
    public void EnvironmentExitApiAttribute_GoesOnClassesAndActions_AndIsInherited()
    {
        var usage = (AttributeUsageAttribute)Attribute.GetCustomAttribute(typeof(EnvironmentExitApiAttribute), typeof(AttributeUsageAttribute))!;

        Assert.Equal(AttributeTargets.Class | AttributeTargets.Method, usage.ValidOn);
        Assert.True(usage.Inherited);
        Assert.False(usage.AllowMultiple);
    }

    // ---- the opt-out attribute ----

    [Fact]
    public void RootConsoleApiAttribute_GoesOnClassesAndActions_AndIsInherited()
    {
        var usage = (AttributeUsageAttribute)Attribute.GetCustomAttribute(typeof(RootConsoleApiAttribute), typeof(AttributeUsageAttribute))!;

        Assert.Equal(AttributeTargets.Class | AttributeTargets.Method, usage.ValidOn);
        Assert.True(usage.Inherited);
        Assert.False(usage.AllowMultiple);
        Assert.NotEmpty(typeof(DerivedConsoleController).GetCustomAttributes(typeof(RootConsoleApiAttribute), inherit: true));
    }

    // ---- arguments ----

    [Fact]
    public void Constructor_RejectsNullArguments()
    {
        RequestDelegate next = _ => Task.CompletedTask;
        var tenants = Mock.Of<ITenants>();
        var logger = new RecordingLogger<RootTenantGuardMiddleware>();
        var settings = new RootTenantGuardSettings(RootTenantGuardMode.Audit, RootTenantGuardSettings.DefaultSource);

        Assert.Throws<ArgumentNullException>(() => new RootTenantGuardMiddleware(null!, tenants, logger, settings));
        Assert.Throws<ArgumentNullException>(() => new RootTenantGuardMiddleware(next, null!, logger, settings));
        Assert.Throws<ArgumentNullException>(() => new RootTenantGuardMiddleware(next, tenants, null!, settings));
        Assert.Throws<ArgumentNullException>(() => new RootTenantGuardMiddleware(next, tenants, logger, null!));
    }

    [Fact]
    public async Task InvokeAsync_RejectsNullContext()
    {
        var middleware = new RootTenantGuardMiddleware(
            _ => Task.CompletedTask,
            Mock.Of<ITenants>(),
            new RecordingLogger<RootTenantGuardMiddleware>(),
            new RootTenantGuardSettings(RootTenantGuardMode.Enforce, RootTenantGuardSettings.EnvironmentSource));

        await Assert.ThrowsAsync<ArgumentNullException>(() => middleware.InvokeAsync(null!));
    }

    // ---- helpers ----

    private static async Task<GuardRun> RunAsync(RootTenantGuardMode mode, Endpoint? endpoint, Mock<ITenants>? tenants = null)
    {
        tenants ??= CreateTenants();
        return await RunAsync(mode, endpoint, tenants.Object, tenants);
    }

    private static Task<GuardRun> RunAsync(RootTenantGuardMode mode, Endpoint? endpoint, ITenants tenants) =>
        RunAsync(mode, endpoint, tenants, new Mock<ITenants>());

    private static async Task<GuardRun> RunAsync(RootTenantGuardMode mode, Endpoint? endpoint, ITenants tenantsUsed, Mock<ITenants> tenants)
    {
        var logger = new RecordingLogger<RootTenantGuardMiddleware>();
        var nextCalled = false;
        var middleware = new RootTenantGuardMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            tenantsUsed,
            logger,
            new RootTenantGuardSettings(mode, RootTenantGuardSettings.EnvironmentSource));

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/Secrets/Gets/42";
        context.Response.Body = new MemoryStream();
        if (endpoint is not null)
        {
            context.SetEndpoint(endpoint);
        }

        await middleware.InvokeAsync(context);
        return new GuardRun(context, nextCalled, logger, tenants);
    }

    /// <summary>The real <see cref="Tenants"/>, whose database read always throws and whose cache is empty.</summary>
    private static Tenants TenantsWithDatabaseDown()
    {
        var cacheClient = new Mock<ICacheClient>();
        cacheClient
            .Setup(c => c.SubscribeAsync(It.IsAny<string>(), It.IsAny<Action<RedisChannel, RedisValue>>()))
            .Returns(Task.CompletedTask);
        var secret = new Mock<IBlocksSecret>();
        secret.SetupGet(s => s.DatabaseConnectionString).Returns("mongodb://127.0.0.1:1");
        secret.SetupGet(s => s.RootDatabaseName).Returns("tenants-down");

        var collection = new Mock<IMongoCollection<Blocks.Genesis.Tenant>>();
        collection
            .Setup(c => c.FindSync(
                It.IsAny<FilterDefinition<Blocks.Genesis.Tenant>>(),
                It.IsAny<FindOptions<Blocks.Genesis.Tenant, Blocks.Genesis.Tenant>>(),
                It.IsAny<CancellationToken>()))
            .Throws(new TimeoutException("database unavailable"));
        var database = new Mock<IMongoDatabase>();
        database
            .Setup(d => d.GetCollection<Blocks.Genesis.Tenant>(It.IsAny<string>(), It.IsAny<MongoCollectionSettings>()))
            .Returns(collection.Object);

        var tenants = new Tenants(new Mock<ILogger<Tenants>>().Object, secret.Object, cacheClient.Object);
        typeof(Tenants)
            .GetField("_database", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(tenants, database.Object);
        return tenants;
    }

    private static Mock<ITenants> CreateTenants()
    {
        var tenants = new Mock<ITenants>();
        tenants.Setup(t => t.GetTenantByID(RootTenant)).Returns(MakeTenant(RootTenant, isRootTenant: true));
        tenants.Setup(t => t.GetTenantByID(OtherRootTenant)).Returns(MakeTenant(OtherRootTenant, isRootTenant: true));
        tenants.Setup(t => t.GetTenantByID(ProjectTenant)).Returns(MakeTenant(ProjectTenant, isRootTenant: false));
        return tenants;
    }

    private static RouteEndpoint ApiEndpoint(params object[] metadata) => new(
        _ => Task.CompletedTask,
        RoutePatternFactory.Parse(RouteTemplate),
        order: 0,
        new EndpointMetadataCollection(metadata),
        EndpointName);

    private static void SetToken(
        string tenantId,
        string requestTenantId,
        bool impersonated = false,
        string? userId = "user-1",
        string? clientId = null,
        bool isAuthenticated = true)
    {
        BlocksContext.SetContext(BlocksContext.Create(
            tenantId, [], userId, isAuthenticated, "", "", DateTime.MinValue, "", [], "", "", "", "", requestTenantId,
            impersonated: impersonated, clientId: clientId));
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

    private static string ReadBody(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static void AssertPassedSilently(GuardRun run)
    {
        Assert.True(run.NextCalled);
        Assert.Equal(StatusCodes.Status200OK, run.Context.Response.StatusCode);
        Assert.Empty(run.Logger.Entries);
    }

    private static void AssertRefused(GuardRun run, string reason) =>
        AssertViolation(run, RootTenantGuardMode.Enforce, reason);

    private static void AssertViolation(GuardRun run, RootTenantGuardMode mode, string reason)
    {
        var refused = mode == RootTenantGuardMode.Enforce;
        Assert.Equal(!refused, run.NextCalled);
        Assert.Equal(refused ? StatusCodes.Status403Forbidden : StatusCodes.Status200OK, run.Context.Response.StatusCode);

        var entry = Assert.Single(run.Logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(refused ? "Refused:" : "Audited:", entry.Message);
        Assert.Contains("Reason=" + reason, entry.Message);
    }

    private sealed record GuardRun(DefaultHttpContext Context, bool NextCalled, RecordingLogger<RootTenantGuardMiddleware> Logger, Mock<ITenants> Tenants);

    [RootConsoleApi]
    private abstract class BaseConsoleController
    {
    }

    private sealed class DerivedConsoleController : BaseConsoleController
    {
    }
}
