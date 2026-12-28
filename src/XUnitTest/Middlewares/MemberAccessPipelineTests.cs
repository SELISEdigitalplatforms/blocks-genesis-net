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
using System.Text.Json;
using XUnitTest.MemberAccessChecks;
using XUnitTest.TestDoubles;
using static XUnitTest.MemberAccessChecks.FakeRowReader;

namespace XUnitTest.Middlewares;

/// <summary>
/// The member access check inside the real <see cref="ApplicationConfigurations.ConfigureApiBranchMiddleware"/> pipeline,
/// with real MVC controllers, the root tenant guard in front of it, and the request context built from the
/// authenticated claims (spec 6.5, 6.6 and 10).
/// </summary>
[Collection("BlocksAuthStaticState")]
public class MemberAccessPipelineTests
{
    private const string RootTenant = "root-tenant";
    private const string Environment = "t-prod";
    private const string AuthHeader = "X-Test-Auth";
    private const string Email = "member@example.com";

    private const string U1Session = "tenant_id=t-prod;user_id=u1;impersonated=true;email=member@example.com";
    private const string OwnerSession = "tenant_id=t-prod;user_id=owner;impersonated=true";
    private const string StarSession = "tenant_id=t-prod;user_id=star;impersonated=true";
    private const string EmptyGrantsSession = "tenant_id=t-prod;user_id=empty;impersonated=true";
    private const string InvitedSession = "tenant_id=t-prod;user_id=invited;impersonated=true";
    private const string NoUserSession = "tenant_id=t-prod;impersonated=true";
    private const string PlainProjectToken = "tenant_id=t-prod;user_id=u1";
    private const string ProjectClientToken = "tenant_id=t-prod;client_id=project-client";
    private const string PlainRootToken = "tenant_id=root-tenant;user_id=console-user";
    private const string RemovedSession = "tenant_id=t-prod;user_id=removed;impersonated=true";
    private const string DeletedEnvironmentSession = "tenant_id=t-deleted;user_id=u1;impersonated=true";
    private const string PlainDeletedTenantToken = "tenant_id=t-deleted;user_id=u1";
    private const string RootClientToken = "tenant_id=root-tenant;client_id=root-client";
    private const string RootSessionNonMember = "tenant_id=root-tenant;user_id=nobody;impersonated=true";

    // Example 1 and H2.
    [Fact]
    public async Task Enforce_MemberHoldingTheListedOperation_PassesByName()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var response = await host.GetAsync("/api/ma-test/secrets", U1Session);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("secrets", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Refusals());
    }

    // Example 2 and C1: 403 with Feature_Access_Denied and the listed operation; the endpoint does not run.
    [Fact]
    public async Task Enforce_MemberWithoutTheListedOperation_Gets403WithRequiredAccess()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var response = await host.GetAsync("/api/ma-test/secret-value", U1Session);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var errors = await ErrorsOf(response);
        Assert.Equal("Forbidden: Feature_Access_Denied", errors["Message"]);
        Assert.Equal("secrets::reveal", errors["RequiredAccess"]);
        Assert.False(host.EndpointRan);
        var line = Assert.Single(host.Refusals());
        Assert.Contains("Member access Refused: GET api/ma-test/secret-value", line);
        Assert.Contains("Reason=NotGranted RequiredAccess=secrets::reveal TenantId=t-prod UserId=u1", line);
    }

    // RequiredAccess joins every listed operation with ", ".
    [Fact]
    public async Task Enforce_RequiredAccess_ListsEveryOperation()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var response = await host.SendAsync(HttpMethod.Post, "/api/ma-test/gateway", EmptyGrantsSession);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("data-gateway::read-records, data-gateway::change-records", (await ErrorsOf(response))["RequiredAccess"]);
    }

    // Example 2 in Audit, H9: passes, one 8301 line with outcome Audited.
    [Fact]
    public async Task Audit_RefusableRequest_PassesWithOneLine()
    {
        await using var host = await MemberHost.StartAsync("audit");

        var response = await host.GetAsync("/api/ma-test/secret-value", U1Session);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(host.EndpointRan);
        var line = Assert.Single(host.Refusals());
        Assert.Contains("Member access Audited: GET api/ma-test/secret-value", line);
        Assert.Contains("Reason=NotGranted", line);
    }

    [Fact]
    public async Task Audit_AllowedRequest_WritesNoLine()
    {
        await using var host = await MemberHost.StartAsync("Audit");

        var response = await host.GetAsync("/api/ma-test/secrets", U1Session);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.Refusals());
    }

    // Example 3, H3, H4 and C2: full access passes an unlisted endpoint; others get 403 without RequiredAccess.
    [Theory]
    [InlineData(OwnerSession, HttpStatusCode.OK)]
    [InlineData(StarSession, HttpStatusCode.OK)]
    [InlineData(U1Session, HttpStatusCode.Forbidden)]
    public async Task Enforce_UnlistedEndpoint_OnlyFullAccessPasses(string session, HttpStatusCode expected)
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var response = await host.GetAsync("/api/ma-test/unlisted", session);

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Forbidden)
        {
            var errors = await ErrorsOf(response);
            Assert.Equal("Forbidden: Feature_Access_Denied", errors["Message"]);
            Assert.False(errors.ContainsKey("RequiredAccess"));
            Assert.Contains("Reason=NotListed RequiredAccess=-", Assert.Single(host.Refusals()));
        }
    }

    // Example 4: the owner passes everywhere, listed or not.
    [Theory]
    [InlineData("/api/ma-test/secrets")]
    [InlineData("/api/ma-test/secret-value")]
    [InlineData("/api/ma-test/unlisted")]
    public async Task Enforce_Owner_PassesEverywhere(string path)
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(path, OwnerSession)).StatusCode);
    }

    // Example 5 and C4: no accepted row is refused whatever the grants say.
    [Fact]
    public async Task Enforce_NotAcceptedRow_IsRefusedAsNotMember()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var response = await host.GetAsync("/api/ma-test/me", InvitedSession);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False((await ErrorsOf(response)).ContainsKey("RequiredAccess"));
        Assert.Contains("Reason=NotMember", Assert.Single(host.Refusals()));
    }

    // C5: an environment session without a user id is refused.
    [Fact]
    public async Task Enforce_SessionWithoutUser_IsRefused()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var response = await host.GetAsync("/api/ma-test/me", NoUserSession);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("Reason=NotMember RequiredAccess=- TenantId=t-prod UserId=-", Assert.Single(host.Refusals()));
        Assert.Equal(0, host.Reader.Reads);
    }

    // Example 7 and H5: open lets every member through, even with no grants.
    [Fact]
    public async Task Enforce_OpenEndpoint_LetsEveryMemberThrough()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/ma-test/me", EmptyGrantsSession)).StatusCode);
    }

    // Example 8 and H7: an endpoint without a method matches its ANY entry.
    [Fact]
    public async Task Enforce_EndpointWithoutMethod_MatchesAnyEntry()
    {
        await using var host = await MemberHost.StartAsync("Enforce");
        host.Reader.Set(Environment, "u1", Member("data-gateway::read-records"));

        var response = await host.SendAsync(HttpMethod.Post, "/api/ma-test/gateway", U1Session);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // Example 9 and H6: the route entry decides over the listed name.
    [Fact]
    public async Task Enforce_RouteEntryOverridesTheName()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var response = await host.GetAsync("/api/ma-test/named-and-routed", U1Session);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // the name would need secrets::reveal
    }

    // Example 6 and H8: plain tokens and a project's own client token are not checked.
    [Theory]
    [InlineData(PlainProjectToken)]
    [InlineData(ProjectClientToken)]
    public async Task Enforce_NonEnvironmentSessions_AreNotChecked(string identity)
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var response = await host.GetAsync("/api/ma-test/unlisted", identity);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.Refusals());
        Assert.Equal(0, host.Reader.Reads);
    }

    // C10: no header, cookie or query value decides whether the check applies.
    [Fact]
    public async Task Enforce_CallerValues_DoNotDecideWhetherTheCheckApplies()
    {
        await using var host = await MemberHost.StartAsync("Enforce");
        var extra = new Dictionary<string, string>
        {
            ["impersonated"] = "false",
            ["x-impersonated"] = "false",
            ["Referer"] = "https://console.example.com/",
            ["Cookie"] = "impersonated=false",
        };

        var session = await host.SendAsync(HttpMethod.Get, "/api/ma-test/unlisted?impersonated=false", U1Session, extra);
        extra["impersonated"] = "true";
        extra["Cookie"] = "impersonated=true";
        var plain = await host.SendAsync(HttpMethod.Get, "/api/ma-test/unlisted?impersonated=true", PlainProjectToken, extra);

        Assert.Equal(HttpStatusCode.Forbidden, session.StatusCode);
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
    }

    // C11: a page shell, an anonymous endpoint and an unrouted request are not checked; nor is an unauthenticated one.
    [Fact]
    public async Task Enforce_PageShellAnonymousAndUnauthenticated_AreNotChecked()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var shell = await host.GetAsync("/secrets/page", InvitedSession);
        var anonymous = await host.GetAsync("/api/ma-test/public", InvitedSession);
        var unauthenticated = await host.GetAsync("/api/ma-test/unlisted", identity: null);

        Assert.Equal(HttpStatusCode.OK, shell.StatusCode);
        Assert.Equal("shell", await shell.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Empty(host.Refusals());
        Assert.Equal(0, host.Reader.Reads);
    }

    // C12 and D3: root tenant guard first, unchanged, then this check.
    [Fact]
    public async Task Enforce_RootTenantGuardRunsFirst_ThenTheMemberCheck()
    {
        await using var host = await MemberHost.StartAsync("Enforce", rootGuardMode: "Enforce");

        // Both would refuse: the guard answers, and the member check never runs.
        var plainRoot = await host.GetAsync("/api/ma-test/unlisted", PlainRootToken, RootTenant);
        Assert.Equal(HttpStatusCode.Forbidden, plainRoot.StatusCode);
        Assert.Contains("Root_Tenant_Token_Not_Allowed", await plainRoot.Content.ReadAsStringAsync());
        Assert.Empty(host.Refusals());

        // An environment session into root that the guard lets through is then checked like any other.
        var rootSession = await host.GetAsync("/api/ma-test/unlisted", RootSessionNonMember, RootTenant);
        Assert.Equal(HttpStatusCode.Forbidden, rootSession.StatusCode);
        Assert.Contains("Feature_Access_Denied", await rootSession.Content.ReadAsStringAsync());
        Assert.Contains("Reason=NotMember RequiredAccess=- TenantId=root-tenant UserId=nobody", Assert.Single(host.Refusals()));
    }

    // ---- leaving an environment the session has lost: both checks on, the request tenant is root as the console sends it ----

    // Removed from the environment while inside it: who am I and leave work, everything else stays refused.
    [Fact]
    public async Task Enforce_RemovedMember_CanOnlyReachTheExitEndpoints()
    {
        await using var host = await MemberHost.StartAsync("Enforce", rootGuardMode: "Enforce");

        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/ma-test/session", RemovedSession, RootTenant)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Post, "/api/ma-test/leave", RemovedSession, blocksKey: RootTenant)).StatusCode);
        Assert.Empty(host.Refusals());
        Assert.Equal(0, host.Reader.Reads);

        foreach (var path in new[] { "/api/ma-test/me", "/api/ma-test/secrets", "/api/ma-test/unlisted" })
        {
            var response = await host.GetAsync(path, RemovedSession, RootTenant);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("Forbidden: Feature_Access_Denied", (await ErrorsOf(response))["Message"]);
        }

        Assert.All(host.Refusals(), line => Assert.Contains("Reason=NotMember", line));
    }

    // The environment was deleted while the person was inside it.
    [Theory]
    [InlineData("Enforce")]
    [InlineData("Audit")]
    [InlineData("Off")] // the root tenant guard alone already refused it
    public async Task DeletedEnvironment_CanOnlyReachTheExitEndpoints(string memberMode)
    {
        await using var host = await MemberHost.StartAsync(memberMode, rootGuardMode: "Enforce");

        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/ma-test/session", DeletedEnvironmentSession, RootTenant)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Post, "/api/ma-test/leave", DeletedEnvironmentSession, blocksKey: RootTenant)).StatusCode);
        Assert.Empty(host.Logs.WithId(8201));

        foreach (var path in new[] { "/api/ma-test/me", "/api/ma-test/secrets", "/api/ma-test/unlisted" })
        {
            var response = await host.GetAsync(path, DeletedEnvironmentSession, RootTenant);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("Root_Tenant_Token_Not_Allowed", await response.Content.ReadAsStringAsync());
        }

        Assert.Empty(host.Refusals());
    }

    // [EnvironmentExitApi] alone does not open the endpoint to anyone who is not in an environment session.
    [Theory]
    [InlineData(PlainRootToken)]
    [InlineData(RootClientToken)]
    [InlineData(PlainDeletedTenantToken)]
    public async Task Enforce_ExitEndpoint_StaysClosedToRootAndUnknownTokens(string identity)
    {
        await using var host = await MemberHost.StartAsync("Enforce", rootGuardMode: "Enforce");

        var response = await host.SendAsync(HttpMethod.Post, "/api/ma-test/leave", identity, blocksKey: RootTenant);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("Root_Tenant_Token_Not_Allowed", await response.Content.ReadAsStringAsync());
        Assert.False(host.EndpointRan);
    }

    // With both attributes the console's own token gets in as before, and so does a lost session.
    [Fact]
    public async Task Enforce_EndpointWithBothAttributes_ServesConsoleTokenAndSessions()
    {
        await using var host = await MemberHost.StartAsync("Enforce", rootGuardMode: "Enforce");

        foreach (var identity in new[] { PlainRootToken, U1Session, OwnerSession, RemovedSession, DeletedEnvironmentSession })
        {
            Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/ma-test/session", identity, RootTenant)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/api/ma-test/session", identity: null, RootTenant)).StatusCode);
    }

    // Leaving works too when the membership cannot be read and when no list has been read yet.
    [Fact]
    public async Task Enforce_ExitEndpoint_WorksWithoutMembershipAndWithoutList()
    {
        await using var host = await MemberHost.StartAsync("Enforce", document: null, rootGuardMode: "Enforce");
        host.Reader.Failure = new TimeoutException("database unreachable");

        var response = await host.SendAsync(HttpMethod.Post, "/api/ma-test/leave", U1Session, blocksKey: RootTenant);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.Logs.WithId(8307));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.GetAsync("/api/ma-test/me", U1Session, RootTenant)).StatusCode);
    }

    // C6: the membership read fails: 503 in Enforce, passes in Audit, one error line, nothing cached.
    [Theory]
    [InlineData("Enforce", HttpStatusCode.ServiceUnavailable)]
    [InlineData("Audit", HttpStatusCode.OK)]
    public async Task MembershipReadFails_503InEnforce_PassInAudit(string mode, HttpStatusCode expected)
    {
        await using var host = await MemberHost.StartAsync(mode);
        host.Reader.Failure = new TimeoutException("database unreachable");

        var response = await host.GetAsync("/api/ma-test/secrets", U1Session);

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.ServiceUnavailable)
        {
            Assert.Equal("Service_Unavailable: Member_Access_Unavailable", (await ErrorsOf(response))["Message"]);
        }

        var error = Assert.Single(host.Logs.WithId(8307));
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Contains("TimeoutException", error.Message);
        Assert.DoesNotContain("database unreachable", error.Message);

        host.Reader.Failure = null;
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/ma-test/secrets", U1Session)).StatusCode);
        Assert.Equal(2, host.Reader.Reads);
    }

    // C3: no document ever read: members without full access are refused, owners and * pass.
    [Theory]
    [InlineData(U1Session, HttpStatusCode.Forbidden)]
    [InlineData(OwnerSession, HttpStatusCode.OK)]
    [InlineData(StarSession, HttpStatusCode.OK)]
    public async Task Enforce_NoDocument_RefusesAllButFullAccess(string session, HttpStatusCode expected)
    {
        await using var host = await MemberHost.StartAsync("Enforce", document: null);

        var response = await host.GetAsync("/api/ma-test/secrets", session);

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Forbidden)
        {
            Assert.Contains("Reason=ListNotLoaded", Assert.Single(host.Refusals()));
        }
    }

    // H13: later code reads the member's access from HttpContext with no second read.
    [Fact]
    public async Task CheckedRequest_OffersTheAccessThroughHttpContext()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var first = await host.GetAsync("/api/ma-test/whoami", U1Session);
        var second = await host.GetAsync("/api/ma-test/whoami", U1Session);

        Assert.Equal("member:secrets::view", await first.Content.ReadAsStringAsync());
        Assert.Equal("member:secrets::view", await second.Content.ReadAsStringAsync());
        Assert.Equal(1, host.Reader.Reads); // the second request is served from the cache
    }

    [Fact]
    public async Task NotCheckedRequest_HasNoAccessOnHttpContext()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        var response = await host.GetAsync("/api/ma-test/whoami", PlainProjectToken);

        Assert.Equal("none", await response.Content.ReadAsStringAsync());
    }

    // H12: at startup the mode, the key and every covered endpoint the document does not list are logged.
    [Fact]
    public async Task Startup_LogsModeKeyAndUnlistedEndpoints()
    {
        await using var host = await MemberHost.StartAsync("Enforce");

        Assert.Contains("Mode=Enforce Source=environment", Assert.Single(host.Logs.WithId(8302)).Message);
        Assert.Contains("found under key project-feature-guards:member-access-test", Assert.Single(host.Logs.WithId(8304)).Message);
        var notListed = host.Logs.WithId(8305).Select(e => e.Message).ToList();
        Assert.Contains(notListed, m => m.Contains("\"GET /api/ma-test/unlisted\""));
        Assert.DoesNotContain(notListed, m => m.Contains("public", StringComparison.Ordinal));
        Assert.DoesNotContain(notListed, m => m.Contains("ma-test/leave", StringComparison.Ordinal));
        Assert.DoesNotContain(notListed, m => m.Contains("{*path}", StringComparison.Ordinal));
    }

    // H1: not set means no middleware, no document read and no timer; every request answers as before.
    [Theory]
    [InlineData(null)]
    [InlineData("Off")]
    [InlineData("enforced")] // C13: unknown is Off, with one warning, and the service starts
    public async Task Off_AddsNothingAndReadsNothing(string? mode)
    {
        await using var host = await MemberHost.StartAsync(mode);

        var response = await host.GetAsync("/api/ma-test/secret-value", InvitedSession);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.Refusals());
        Assert.Equal(0, host.Reader.Reads);
        Assert.Equal(0, host.DocumentReads);
        Assert.Equal(0, host.Clock.PendingTimers);
        Assert.Empty(host.Logs.WithId(8304));
        Assert.Equal(mode == "enforced" ? 1 : 0, host.Logs.WithId(8303).Count);
    }

    // C15: no token, query string, email or body in any line of this feature.
    [Fact]
    public async Task LogLines_CarryNoTokenQueryEmailOrBody()
    {
        await using var host = await MemberHost.StartAsync("Audit");
        host.Reader.Failure = null;

        await host.SendAsync(HttpMethod.Post, "/api/ma-test/gateway?code=query-secret", U1Session, body: "{\"password\":\"body-secret\"}");
        host.Reader.Failure = new InvalidOperationException("boom");
        await host.SendAsync(HttpMethod.Get, "/api/ma-test/secrets?code=query-secret", "tenant_id=t-prod;user_id=other;impersonated=true;email=member@example.com");

        var lines = host.Logs.Entries.Where(e => e.EventId is >= 8301 and <= 8308).Select(e => e.Message).ToList();
        Assert.NotEmpty(host.Refusals());
        Assert.NotEmpty(host.Logs.WithId(8307));
        Assert.All(lines, line =>
        {
            Assert.DoesNotContain("query-secret", line);
            Assert.DoesNotContain("body-secret", line);
            Assert.DoesNotContain(Email, line);
            Assert.DoesNotContain(U1Session, line);
            Assert.DoesNotContain("?", line);
        });
    }

    private static async Task<Dictionary<string, string>> ErrorsOf(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("IsSuccess").GetBoolean());
        return json.RootElement.GetProperty("Errors").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
    }

    private sealed class MemberHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;
        private readonly Mock<IKeyValueStore> _store;
        private readonly bool _originalTestMode;
        private readonly IHttpContextAccessor? _originalAccessor;

        private MemberHost(WebApplication app, Mock<IKeyValueStore> store, FakeRowReader reader, RecordingLogger logs, ManualClock clock, bool originalTestMode, IHttpContextAccessor? originalAccessor)
        {
            _app = app;
            _client = app.GetTestClient();
            _store = store;
            Reader = reader;
            Logs = logs;
            Clock = clock;
            _originalTestMode = originalTestMode;
            _originalAccessor = originalAccessor;
        }

        public FakeRowReader Reader { get; }

        public RecordingLogger Logs { get; }

        public ManualClock Clock { get; }

        public bool EndpointRan => _app.Services.GetRequiredService<EndpointProbe>().Ran;

        public int DocumentReads => _store.Invocations.Count(i => i.Method.Name == nameof(IKeyValueStore.GetAsync));

        public static Task<MemberHost> StartAsync(string? mode, string? rootGuardMode = "Off") =>
            StartAsync(mode, GuardDocuments.With(
                ("example::secret::gets", ["secrets::view"]),
                ("example::secret::get-value", ["secrets::reveal"]),
                ("x::y::z", ["secrets::reveal"]),
                ("GET /api/ma-test/named-and-routed", ["secrets::view"]),
                ("ANY /api/ma-test/gateway", ["data-gateway::read-records", "data-gateway::change-records"]),
                ("GET /api/ma-test/me", ["open"]),
                ("GET /api/ma-test/whoami", ["open"])), rootGuardMode);

        public static async Task<MemberHost> StartAsync(string? mode, ProjectFeatureGuards? document, string? rootGuardMode = "Off")
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            var logs = new RecordingLogger();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(new RecordingLoggerProvider(logs));

            var tenants = new Mock<ITenants>();
            tenants.Setup(t => t.GetTenantByID(RootTenant)).Returns(MakeTenant(RootTenant, isRootTenant: true));
            tenants.Setup(t => t.GetTenantByID(Environment)).Returns(MakeTenant(Environment, isRootTenant: false));

            var reader = new FakeRowReader()
                .Set(Environment, "u1", Member("secrets::view"))
                .Set(Environment, "owner", Owner())
                .Set(Environment, "star", Member("*"))
                .Set(Environment, "empty", Member())
                .Set(Environment, "invited", Invited("*"));
            var clock = new ManualClock();
            var store = new Mock<IKeyValueStore>();
            store.Setup(s => s.GetAsync<ProjectFeatureGuards>("project-feature-guards:member-access-test", false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(document);

            builder.Services.AddSingleton(tenants.Object);
            builder.Services.AddSingleton(Mock.Of<ICryptoService>());
            builder.Services.AddSingleton(Mock.Of<IBlocksSecret>(s =>
                s.DatabaseConnectionString == "mongodb://127.0.0.1:27017" && s.RootDatabaseName == "member-access-pipeline" && s.ServiceName == "member-access-test"));
            builder.Services.AddSingleton(store.Object);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton<EndpointProbe>();
            // The service's own reader: a fake in place of the root ProjectPeoples collection.
            builder.Services.AddSingleton<IMemberAccess>(new MemberAccessService(reader, clock));
            builder.Services.AddHttpContextAccessor();
            builder.Services
                .AddControllers()
                .ConfigureApplicationPartManager(manager =>
                {
                    manager.ApplicationParts.Clear();
                    manager.ApplicationParts.Add(new TestControllersPart(typeof(MemberAccessTestController)));
                });
            builder.Services
                .AddAuthentication("Test")
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
            builder.Services.AddAuthorization(options => options.AddPolicy("Protected", p => p.RequireAuthenticatedUser()));

            // The same registrations ConfigureServices performs, with the modes from a fake environment.
            builder.Services.AddRootTenantGuard(name => name == BlocksConstants.RootTenantGuardModeEnvironmentVariable ? rootGuardMode : null);
            builder.Services.AddMemberAccess(name => name == BlocksConstants.MemberAccessModeEnvironmentVariable ? mode : null);

            var app = builder.Build();
            app.UseRouting();
            ApplicationConfigurations.ConfigureApiBranchMiddleware(app);
            app.MapControllers();
            // A page shell: a catch-all endpoint of the same pipeline that needs a signed-in user.
            app.MapFallback("{*path}", context => context.Response.WriteAsync("shell")).RequireAuthorization();

            var originalTestMode = BlocksContext.IsTestMode;
            var originalAccessor = BlocksHttpContextAccessor.Instance;
            BlocksContext.IsTestMode = false;
            BlocksContext.ClearContext();
            BlocksHttpContextAccessor.Instance = app.Services.GetRequiredService<IHttpContextAccessor>();

            await app.StartAsync();
            clock.Advance(TimeSpan.Zero); // the first document read, due when the application has started
            return new MemberHost(app, store, reader, logs, clock, originalTestMode, originalAccessor);
        }

        public Task<HttpResponseMessage> GetAsync(string path, string? identity, string blocksKey = Environment) =>
            SendAsync(HttpMethod.Get, path, identity, blocksKey: blocksKey);

        public Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string path,
            string? identity,
            IDictionary<string, string>? headers = null,
            string? body = null,
            string blocksKey = Environment)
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

            if (body is not null)
            {
                request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            }

            return _client.SendAsync(request);
        }

        public List<string> Refusals() => Logs.WithId(8301).Select(e => e.Message).ToList();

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
        public override string Name => "MemberAccessTestControllers";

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

/// <summary>Records whether an endpoint of <see cref="MemberAccessTestController"/> ran.</summary>
public sealed class EndpointProbe
{
    public bool Ran { get; set; }
}

[ApiController]
[Authorize]
[Route("api/ma-test")]
public sealed class MemberAccessTestController(EndpointProbe probe) : ControllerBase
{
    [HttpGet("secrets")]
    [ProtectedEndPoint("example::secret::gets")]
    public IActionResult Secrets() => Ran("secrets");

    [HttpGet("secret-value")]
    [ProtectedEndPoint("example::secret::get-value")]
    public IActionResult SecretValue() => Ran("value");

    [HttpGet("named-and-routed")]
    [ProtectedEndPoint("x::y::z")]
    public IActionResult NamedAndRouted() => Ran("routed");

    [Route("gateway")]
    public IActionResult Gateway() => Ran("gateway");

    [HttpGet("me")]
    public IActionResult Me() => Ran("me");

    [HttpGet("unlisted")]
    public IActionResult Unlisted() => Ran("unlisted");

    [HttpGet("public")]
    [AllowAnonymous]
    public IActionResult Public() => Ran("public");

    [HttpGet("session")]
    [RootConsoleApi]
    [EnvironmentExitApi]
    public IActionResult Session() => Ran("session");

    [HttpPost("leave")]
    [EnvironmentExitApi]
    public IActionResult Leave() => Ran("left");

    [HttpGet("whoami")]
    public IActionResult WhoAmI()
    {
        var access = HttpContext.GetMemberAccess();
        return Ran(access is null ? "none" : $"{(access.IsMember ? "member" : "not-member")}:{string.Join(",", access.Operations)}");
    }

    private ContentResult Ran(string content)
    {
        probe.Ran = true;
        return Content(content);
    }
}
