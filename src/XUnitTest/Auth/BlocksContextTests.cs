using Blocks.Genesis;
using Microsoft.AspNetCore.Http;
using System.Security.Claims;
using System.Text.Json;

namespace XUnitTest.Auth;

[Collection("BlocksAuthStaticState")]
public class BlocksContextTests : IDisposable
{
    public BlocksContextTests()
    {
        BlocksContext.IsTestMode = true;
        BlocksContext.ClearContext();
        BlocksHttpContextAccessor.Instance = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
    }

    public void Dispose()
    {
        BlocksContext.ClearContext();
        BlocksContext.IsTestMode = false;
        BlocksHttpContextAccessor.Instance = null;
    }

    [Fact]
    public void CreateFromClaimsIdentity_ShouldReadClaims()
    {
        BlocksHttpContextAccessor.Instance = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };

        var identity = new ClaimsIdentity(
        [
            new Claim(BlocksContext.TENANT_ID_CLAIM, "tenant-1"),
            new Claim(BlocksContext.USER_ID_CLAIM, "user-1"),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim(BlocksContext.PERMISSION_CLAIM, "read"),
            new Claim(BlocksContext.EMAIL_CLAIM, "u@example.com")
        ], "Bearer");

        var context = BlocksContext.CreateFromClaimsIdentity(identity);

        Assert.Equal("tenant-1", context.TenantId);
        Assert.Equal("user-1", context.UserId);
        Assert.Contains("admin", context.Roles);
        Assert.Contains("read", context.Permissions);
        Assert.Equal("u@example.com", context.Email);
        Assert.Equal(string.Empty, context.ClientId);
    }

#pragma warning disable CA1707, CA2007 // same naming and await style as the tests around it
    // The background mark (blocks-genesis-net#255): only the exact claim value "true" counts.
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, false)]
    [InlineData("True", false)]
    [InlineData("TRUE", false)]
    public void CreateFromClaimsIdentity_IsBackground_OnlyForExactTrue(string? value, bool expected)
    {
        var claims = new List<Claim> { new(BlocksContext.TENANT_ID_CLAIM, "tenant-1"), new(BlocksContext.USER_ID_CLAIM, "user-1") };
        if (value is not null)
        {
            claims.Add(new Claim(BlocksContext.BACKGROUND_CLAIM, value));
        }

        var context = BlocksContext.CreateFromClaimsIdentity(new ClaimsIdentity(claims, "Bearer"));

        Assert.Equal(expected, context.IsBackground);
    }

    // The mark is not a parameter of Create, is not serialized and is not sent with messages.
    [Fact]
    public void IsBackground_NotCreatedNotSerializedNotTransported()
    {
        var marked = BlocksContext.CreateFromClaimsIdentity(new ClaimsIdentity(
            [new Claim(BlocksContext.TENANT_ID_CLAIM, "tenant-1"), new Claim(BlocksContext.BACKGROUND_CLAIM, "true")], "Bearer"));
        var created = BlocksContext.Create("tenant-1", [], "user-1", true, null, null, DateTime.MinValue, null, [], null, null, null, null, null);

        Assert.True(marked.IsBackground);
        Assert.False(created.IsBackground);
        Assert.DoesNotContain("IsBackground", JsonSerializer.Serialize(marked), StringComparison.Ordinal);
        Assert.DoesNotContain("IsBackground", JsonSerializer.Serialize(BlocksContext.CreateSanitizedForTransport(marked)), StringComparison.Ordinal);
        Assert.Equal("blocks_background", BlocksContext.BACKGROUND_CLAIM);
    }

#pragma warning restore CA1707, CA2007

    [Fact]
    public void CreateFromClaimsIdentity_ShouldReadClientId_ForClientCredentialToken()
    {
        BlocksHttpContextAccessor.Instance = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };

        var identity = new ClaimsIdentity(
        [
            new Claim(BlocksContext.TENANT_ID_CLAIM, "tenant-1"),
            new Claim(BlocksContext.CLIENT_ID_CLAIM, "client-1")
        ], "Bearer");

        var context = BlocksContext.CreateFromClaimsIdentity(identity);

        Assert.Equal("client-1", context.ClientId);
        Assert.Equal(string.Empty, context.UserId);
    }

    [Fact]
    public void CreateSanitizedForTransport_ShouldCarryClientId()
    {
        var context = BlocksContext.Create(
            tenantId: "tenant-1",
            roles: null,
            userId: null,
            isAuthenticated: true,
            requestUri: null,
            organizationId: null,
            expireOn: DateTime.MinValue,
            email: null,
            permissions: null,
            userName: null,
            phoneNumber: null,
            displayName: null,
            oauthToken: null,
            originalTenantId: "tenant-1",
            clientId: "client-1");

        var sanitized = BlocksContext.CreateSanitizedForTransport(context);
        var clientId = sanitized.GetType().GetProperty("ClientId")?.GetValue(sanitized);

        Assert.Equal("client-1", clientId);
    }
}