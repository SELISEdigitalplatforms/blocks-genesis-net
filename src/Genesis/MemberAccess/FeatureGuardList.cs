using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;

namespace Blocks.Genesis;

/// <summary>
/// The endpoints of a <see cref="ProjectFeatureGuards"/> document, ready for look-up. Replaced as a whole on each
/// successful read.
/// </summary>
/// <remarks>
/// Look-up order: <c>{request method} /{route}</c>, then <c>ANY /{route}</c>, then the endpoint's
/// <c>[ProtectedEndPoint]</c> name; the first match wins. Routes and methods ignore case; names and operations do not.
/// </remarks>
internal sealed class FeatureGuardList
{
    internal const string AnyMethod = "ANY";

    private readonly Dictionary<string, string[]> _routes;
    private readonly Dictionary<string, string[]> _names;

    private FeatureGuardList(Dictionary<string, string[]> routes, Dictionary<string, string[]> names)
    {
        _routes = routes;
        _names = names;
    }

    /// <summary>Route entries, normalized to <c>METHOD /route</c>.</summary>
    internal IEnumerable<string> RouteEntries => _routes.Keys;

    /// <summary>Name entries.</summary>
    internal IEnumerable<string> NameEntries => _names.Keys;

    internal int Count => _routes.Count + _names.Count;

    public static FeatureGuardList Compile(ProjectFeatureGuards document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var routes = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (key, operations) in document.Endpoints ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            var listed = operations?.Where(o => !string.IsNullOrWhiteSpace(o)).ToList() ?? [];
            if (listed.Count == 0 || string.IsNullOrWhiteSpace(key))
            {
                continue; // an empty list counts as not listed
            }

            var target = TryParseRouteEntry(key, out var routeEntry) ? routes : names;
            var entryKey = routeEntry ?? key;
            if (target.TryGetValue(entryKey, out var existing))
            {
                existing.AddRange(listed.Where(o => !existing.Contains(o, StringComparer.Ordinal)));
            }
            else
            {
                target[entryKey] = listed.Distinct(StringComparer.Ordinal).ToList();
            }
        }

        return new FeatureGuardList(
            routes.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.OrdinalIgnoreCase),
            names.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal));
    }

    /// <summary>The operations listed for a request to <paramref name="endpoint"/>, or null when it is not listed.</summary>
    public IReadOnlyList<string>? Find(string requestMethod, Endpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        var route = MemberAccessEndpoints.RouteText(endpoint);
        if (route is not null)
        {
            if (!string.IsNullOrEmpty(requestMethod) && _routes.TryGetValue(RouteEntry(requestMethod, route), out var byMethod))
            {
                return byMethod;
            }

            if (_routes.TryGetValue(RouteEntry(AnyMethod, route), out var byAny))
            {
                return byAny;
            }
        }

        var name = MemberAccessEndpoints.ProtectedName(endpoint);
        return name is not null && _names.TryGetValue(name, out var byName) ? byName : null;
    }

    internal bool HasRoute(string method, string route) => _routes.ContainsKey(RouteEntry(method, route));

    internal bool HasName(string name) => _names.ContainsKey(name);

    /// <summary><c>METHOD /route</c> with one leading slash.</summary>
    internal static string RouteEntry(string method, string route) => $"{method.Trim()} /{route.Trim().TrimStart('/')}";

    // "GET /api/x" or "any api/x": a method made of letters, a space, then the route.
    internal static bool TryParseRouteEntry(string key, out string? entry)
    {
        entry = null;
        var trimmed = key.Trim();
        var space = trimmed.IndexOf(' ', StringComparison.Ordinal);
        if (space <= 0)
        {
            return false;
        }

        var method = trimmed[..space];
        var route = trimmed[(space + 1)..].Trim();
        if (!method.All(char.IsAsciiLetter) || !route.StartsWith('/'))
        {
            return false;
        }

        entry = RouteEntry(method, route);
        return true;
    }
}

/// <summary>What the check reads from an endpoint: whether it is covered, its route text, methods and name.</summary>
internal static class MemberAccessEndpoints
{
    /// <summary>
    /// Covered: a controller action, or a route pattern under <c>api/</c>. A page shell, static files, health and
    /// discovery endpoints are not covered.
    /// </summary>
    public static bool IsCovered(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not null ||
        RouteText(endpoint)?.StartsWith("api/", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Checked for environment sessions: covered, not anonymous, and not marked <see cref="EnvironmentExitApiAttribute"/>.
    /// </summary>
    public static bool IsChecked(Endpoint endpoint) =>
        IsCovered(endpoint) &&
        endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null &&
        endpoint.Metadata.GetMetadata<EnvironmentExitApiAttribute>() is null;

    /// <summary>The route pattern text without leading slashes, or null.</summary>
    public static string? RouteText(Endpoint endpoint) =>
        (endpoint as RouteEndpoint)?.RoutePattern.RawText?.Trim().TrimStart('/');

    /// <summary>The methods the endpoint declares; empty when it declares none (<c>ANY</c>).</summary>
    public static IReadOnlyList<string> Methods(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];

    /// <summary>The <c>[ProtectedEndPoint]</c> name, or null.</summary>
    public static string? ProtectedName(Endpoint endpoint)
    {
        var name = endpoint.Metadata.GetMetadata<ProtectedEndPointAttribute>()?.ResourceName;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }
}
