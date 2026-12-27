namespace Blocks.Genesis;

/// <summary>
/// Keeps this endpoint reachable for an environment session (an impersonation) that has lost its environment: the
/// person was removed from it, or the environment was deleted while they were inside. Without it such a session can
/// neither leave the environment nor sign out.
/// </summary>
/// <remarks>
/// <para>
/// Two checks read it, and only for environment sessions:
/// <list type="bullet">
///   <item><see cref="MemberAccessMiddleware"/> does not check the endpoint, so a removed member passes. Nothing is
///   read, and <see cref="MemberAccessExtensions.GetMemberAccess"/> is null there.</item>
///   <item><see cref="RootTenantGuardMiddleware"/> lets a session through whose environment is not found, when the
///   request's own tenant is found and is the root tenant. Every other refusal stays: a plain root token, a machine
///   token and a lookup that fails are refused as on any endpoint. To let a console user's own token in, the endpoint
///   needs <see cref="RootConsoleApiAttribute"/> as well.</item>
/// </list>
/// </para>
/// <para>
/// Put it only on the endpoints a session needs to end itself: who am I, the session's status, leave the environment,
/// sign out. Such an endpoint must not read or change the environment's data, because nobody has checked that the
/// caller still belongs to it.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class EnvironmentExitApiAttribute : Attribute
{
}
