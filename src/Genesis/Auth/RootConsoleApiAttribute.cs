namespace Blocks.Genesis;

/// <summary>
/// Lets a token of the root tenant call this endpoint without an impersonation into root: a console user's
/// own token, or a machine (client credentials) token of the root tenant. <see cref="RootTenantGuardMiddleware"/>
/// skips endpoints that carry it.
/// </summary>
/// <remarks>
/// <para>
/// Use it sparingly, and only on endpoints the console calls with its own sign-in on purpose (say, listing the
/// caller's projects). Put it on the controller class only when every action of the controller is such an endpoint;
/// otherwise put it on the actions.
/// </para>
/// <para>
/// The endpoint must still check what the caller may do. Every console user signs in to the root tenant and holds
/// every root permission there, so <see cref="ProtectedEndPointAttribute"/> alone does not keep one console user away
/// from another user's data or from root data: scope the data to the caller (for example by
/// <see cref="BlocksContext.UserId"/>) or check it in the endpoint.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class RootConsoleApiAttribute : Attribute
{
}
