#pragma warning disable CA1707 // test naming, as the tests next to this file
using Blocks.Genesis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace XUnitTest.MemberAccessChecks;

/// <summary>Spec 6.2: the list document, its keys and the look-up order.</summary>
public class FeatureGuardListTests
{
    internal static RouteEndpoint Ep(string route, string[]? methods = null, string? name = null, bool controller = false, bool anonymous = false, bool exit = false, string? display = null)
    {
        var metadata = new List<object>();
        if (methods is not null)
        {
            metadata.Add(new HttpMethodMetadata(methods));
        }

        if (name is not null)
        {
            metadata.Add(new ProtectedEndPointAttribute(name));
        }

        if (controller)
        {
            metadata.Add(new ControllerActionDescriptor());
        }

        if (anonymous)
        {
            metadata.Add(new AllowAnonymousAttribute());
        }

        if (exit)
        {
            metadata.Add(new EnvironmentExitApiAttribute());
        }

        return new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(route), 0, new EndpointMetadataCollection(metadata), display ?? route);
    }

    private static readonly FeatureGuardList _example = FeatureGuardList.Compile(GuardDocuments.Example());

    [Fact]
    public void Name_FindsItsOperations()
    {
        Assert.Equal(["secrets::view"], _example.Find("GET", Ep("api/secrets", ["GET"], name: "example::secret::gets")));
        Assert.Equal(["secrets::reveal"], _example.Find("GET", Ep("api/secrets/value", ["GET"], name: "example::secret::get-value")));
    }

    // Names and operations are case sensitive.
    [Fact]
    public void Name_IsCaseSensitive()
    {
        Assert.Null(_example.Find("GET", Ep("api/secrets", ["GET"], name: "Example::Secret::Gets")));
    }

    // Routes and methods ignore case; one leading slash either way.
    [Theory]
    [InlineData("POST", "api/os/Webhooks/Save")]
    [InlineData("post", "/API/OS/webhooks/save")]
    public void RouteEntry_IgnoresCaseOfRouteAndMethod(string method, string route)
    {
        Assert.Equal(["webhooks::manage"], _example.Find(method, Ep(route, ["POST"])));
    }

    [Fact]
    public void RouteEntry_ForAnotherMethod_DoesNotMatch()
    {
        Assert.Null(_example.Find("DELETE", Ep("api/os/Webhooks/Save", ["DELETE"])));
    }

    // H7, example 8: an endpoint that declares no method matches its ANY entry.
    [Fact]
    public void AnyEntry_MatchesAnEndpointWithoutMethod()
    {
        var found = _example.Find("POST", Ep("api/data/gateway"));

        Assert.Equal(["data-gateway::read-records", "data-gateway::change-records"], found);
    }

    // H6, example 9: the route entry overrides the name; the method entry comes before ANY.
    [Fact]
    public void LookUpOrder_MethodThenAnyThenName()
    {
        var list = FeatureGuardList.Compile(GuardDocuments.With(
            ("x::y::z", ["by-name"]),
            ("ANY /api/x", ["by-any"]),
            ("GET /api/x", ["by-method"])));

        Assert.Equal(["by-method"], list.Find("GET", Ep("api/x", ["GET", "POST"], name: "x::y::z")));
        Assert.Equal(["by-any"], list.Find("POST", Ep("api/x", ["GET", "POST"], name: "x::y::z")));
        Assert.Equal(["by-name"], list.Find("GET", Ep("api/other", ["GET"], name: "x::y::z")));
    }

    // An entry with an empty list counts as not listed; blank operations are dropped.
    [Fact]
    public void EmptyEntries_AreNotListed()
    {
        var list = FeatureGuardList.Compile(GuardDocuments.With(("GET /api/a", []), ("n::empty", ["", " "]), ("GET /api/b", ["", "ok"])));

        Assert.Null(list.Find("GET", Ep("api/a", ["GET"])));
        Assert.Null(list.Find("GET", Ep("api/c", ["GET"], name: "n::empty")));
        Assert.Equal(["ok"], list.Find("GET", Ep("api/b", ["GET"])));
        Assert.Equal(1, list.Count);
    }

    [Fact]
    public void DuplicateRouteEntries_DifferingOnlyInCase_AreMerged()
    {
        var list = FeatureGuardList.Compile(GuardDocuments.With(("GET /api/a", ["one"]), ("get /API/a", ["two", "one"])));

        Assert.Equal(["one", "two"], list.Find("GET", Ep("api/a", ["GET"])));
    }

    [Fact]
    public void MissingEndpoints_IsAnEmptyList()
    {
        var list = FeatureGuardList.Compile(new ProjectFeatureGuards());

        Assert.Equal(0, list.Count);
        Assert.Null(list.Find("GET", Ep("api/a", ["GET"])));
    }

    [Theory]
    [InlineData("GET /api/x", true, "GET /api/x")]
    [InlineData("  any   /api/x ", true, "any /api/x")]
    [InlineData("GET api/x", false, null)]
    [InlineData("example::secret::gets", false, null)]
    [InlineData("GE1 /api/x", false, null)]
    public void RouteEntries_AreRecognised(string key, bool isRoute, string? normalized)
    {
        Assert.Equal(isRoute, FeatureGuardList.TryParseRouteEntry(key, out var entry));
        Assert.Equal(normalized, entry);
    }

    // 6.5 step 1 and D6: controller actions and routes under api/ are covered; a page shell, health and discovery are not.
    [Fact]
    public void Covered_IsControllerActionsAndApiRoutes()
    {
        Assert.True(MemberAccessEndpoints.IsCovered(Ep("api/x", ["GET"])));
        Assert.True(MemberAccessEndpoints.IsCovered(Ep("/Api/x", ["GET"])));
        Assert.True(MemberAccessEndpoints.IsCovered(Ep("internal/thing", ["GET"], controller: true)));
        Assert.False(MemberAccessEndpoints.IsCovered(Ep("{*path}")));
        Assert.False(MemberAccessEndpoints.IsCovered(Ep("health/ready", ["GET"])));
        Assert.False(MemberAccessEndpoints.IsCovered(Ep(".well-known/openid-configuration", ["GET"])));
        Assert.False(MemberAccessEndpoints.IsCovered(new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "plain")));
    }

    // Checked: covered, but not anonymous and not one of the endpoints a session needs to end itself.
    [Fact]
    public void Checked_LeavesOutAnonymousAndExitEndpoints()
    {
        Assert.True(MemberAccessEndpoints.IsChecked(Ep("api/x", ["GET"])));
        Assert.True(MemberAccessEndpoints.IsChecked(Ep("internal/thing", ["GET"], controller: true)));
        Assert.False(MemberAccessEndpoints.IsChecked(Ep("{*path}")));
        Assert.False(MemberAccessEndpoints.IsChecked(Ep("api/public", ["GET"], anonymous: true)));
        Assert.False(MemberAccessEndpoints.IsChecked(Ep("api/leave", ["POST"], exit: true)));
    }

    // 6.2 and 6.4: the document is readable with IKeyValueStore. MongoKeyValueStore turns the stored value to JSON and
    // back into T; this is that same step, with unknown fields that must be ignored.
    [Fact]
    public void Document_DeserializesTheWayTheKeyValueStoreReadsIt_IgnoringUnknownFields()
    {
        var stored = new BsonDocument
        {
            { "service", "example-service" },
            { "version", 3 },
            {
                "features", new BsonArray
                {
                    new BsonDocument
                    {
                        { "id", "secrets" }, { "label", "Secret" }, { "group", "Secrets & Configs" }, { "order", 2 },
                        { "note", "n" }, { "rootOnly", true }, { "icon", "lock" },
                        { "operations", new BsonArray { new BsonDocument { { "id", "reveal" }, { "label", "Reveal value" }, { "warn", "Shows the secret in plain text" }, { "extra", 1 } } } },
                    },
                }
            },
            {
                "endpoints", new BsonDocument
                {
                    { "example::secret::gets", new BsonArray { "secrets::view" } },
                    { "GET /api/data/gateway/{entity:schemaName}/{itemId}", new BsonArray { "data-gateway::read-records" } },
                    { "ANY /api/data/gateway", new BsonArray() },
                }
            },
        };

        var document = BsonSerializer.Deserialize<ProjectFeatureGuards>(stored.ToJson());

        Assert.Equal("example-service", document.Service);
        var feature = Assert.Single(document.Features!);
        Assert.Equal(("secrets", "Secret", "Secrets & Configs", 2, "n", true), (feature.Id, feature.Label, feature.Group, feature.Order, feature.Note, feature.RootOnly));
        var operation = Assert.Single(feature.Operations!);
        Assert.Equal(("reveal", "Reveal value", "Shows the secret in plain text"), (operation.Id, operation.Label, operation.Warn));
        Assert.Equal(3, document.Endpoints!.Count);

        var list = FeatureGuardList.Compile(document);
        Assert.Equal(["data-gateway::read-records"], list.Find("GET", Ep("api/data/gateway/{entity:schemaName}/{itemId}", ["GET"])));
        Assert.Null(list.Find("POST", Ep("api/data/gateway")));
    }

    [Fact]
    public void Key_IsPrefixPlusServiceName()
    {
        Assert.Equal("project-feature-guards:example-service", ProjectFeatureGuards.Key("example-service"));
    }
}
