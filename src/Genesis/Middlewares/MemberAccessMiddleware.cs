using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Blocks.Genesis;

/// <summary>
/// Applies the project owner's per-environment choice of menus and actions to every request made with an environment
/// session, after the root tenant guard.
/// </summary>
/// <remarks>
/// <para>
/// Decided on the signed <see cref="BlocksContext.Impersonated"/> claim only, never on a header, cookie or query value.
/// For a request with a matched endpoint, in this order:
/// <list type="number">
///   <item>not covered (not a controller action and not under <c>api/</c>: a page shell, static files, health): next;</item>
///   <item>anonymous endpoint, endpoint marked <see cref="EnvironmentExitApiAttribute"/> (a removed member must still be
///   able to leave and sign out), unauthenticated request, or not an environment session: next;</item>
///   <item>no accepted membership row, or no user id or tenant id: refused, <c>NotMember</c>;</item>
///   <item>full access (owner, or <c>*</c>): next;</item>
///   <item>endpoint not in the list, or no list read yet: refused, <c>NotListed</c> or <c>ListNotLoaded</c>;</item>
///   <item><c>open</c>, or the member holds any listed operation: next; otherwise refused, <c>NotGranted</c>.</item>
/// </list>
/// The check runs after the permission check and can only narrow it. The member's access is stored on the request from
/// step 3 on (<see cref="MemberAccessExtensions.GetMemberAccess"/>).
/// </para>
/// <para>
/// <see cref="MemberAccessMode.Enforce"/> answers <c>403</c> (<c>503</c> when the membership cannot be read);
/// <see cref="MemberAccessMode.Audit"/> logs the same line and lets the request through.
/// </para>
/// </remarks>
internal sealed class MemberAccessMiddleware
{
    internal const string RefusalMessage = "Forbidden: Feature_Access_Denied";
    internal const string UnavailableMessage = "Service_Unavailable: Member_Access_Unavailable";
    internal const string RequiredAccessField = "RequiredAccess";
    internal const string AuditedOutcome = "Audited";
    internal const string RefusedOutcome = "Refused";

    private const string NoValue = "-";

    private readonly RequestDelegate _next;
    private readonly IMemberAccess _memberAccess;
    private readonly FeatureGuardListLoader _list;
    private readonly ILogger<MemberAccessMiddleware> _logger;
    private readonly bool _enforce;

    public MemberAccessMiddleware(
        RequestDelegate next,
        IMemberAccess memberAccess,
        FeatureGuardListLoader list,
        ILogger<MemberAccessMiddleware> logger,
        MemberAccessSettings settings)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _memberAccess = memberAccess ?? throw new ArgumentNullException(nameof(memberAccess));
        _list = list ?? throw new ArgumentNullException(nameof(list));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(settings);
        _enforce = settings.Mode == MemberAccessMode.Enforce;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var endpoint = context.GetEndpoint();
        if (endpoint is null || !MemberAccessEndpoints.IsChecked(endpoint))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        BlocksHttpContextAccessor.EnsureInitialized(context);
        var blocksContext = BlocksContext.GetContext();
        if (blocksContext is not { IsAuthenticated: true, Impersonated: true })
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        MemberAccess access;
        try
        {
            access = await _memberAccess.GetAsync(blocksContext.TenantId, blocksContext.UserId, fresh: false, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Any read failure is answered (503 or audit pass); nothing is cached.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            MemberAccessLog.MembershipReadFailed(
                _logger,
                ex.GetType().Name,
                _enforce ? RefusedOutcome : AuditedOutcome,
                context.Request.Method,
                RouteOf(endpoint),
                ValueOrDash(blocksContext.TenantId),
                ValueOrDash(blocksContext.UserId));

            if (_enforce)
            {
                await TenantContextHelper.RejectRequest(context, StatusCodes.Status503ServiceUnavailable, UnavailableMessage).ConfigureAwait(false);
                return;
            }

            await _next(context).ConfigureAwait(false);
            return;
        }

        context.Items[MemberAccessExtensions.HttpContextItemKey] = access;

        var (reason, required) = Decide(access, context.Request.Method, endpoint);
        if (reason is null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        MemberAccessLog.Refusal(
            _logger,
            _enforce ? RefusedOutcome : AuditedOutcome,
            context.Request.Method,
            RouteOf(endpoint),
            endpoint.DisplayName ?? NoValue,
            reason.Value,
            required is null ? NoValue : string.Join(", ", required),
            ValueOrDash(blocksContext.TenantId),
            ValueOrDash(blocksContext.UserId));

        if (!_enforce)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (reason == MemberAccessRefusal.NotGranted && required is not null)
        {
            await RejectWithRequiredAccess(context, string.Join(", ", required)).ConfigureAwait(false);
            return;
        }

        await TenantContextHelper.RejectRequest(context, StatusCodes.Status403Forbidden, RefusalMessage).ConfigureAwait(false);
    }

    /// <summary>Null reason when the request may go on; otherwise why it is refused and, for NotGranted, the listed operations.</summary>
    internal (MemberAccessRefusal? Reason, IReadOnlyList<string>? Required) Decide(MemberAccess access, string method, Endpoint endpoint)
    {
        if (!access.IsMember)
        {
            return (MemberAccessRefusal.NotMember, null);
        }

        if (access.IsFull)
        {
            return (null, null);
        }

        var list = _list.Current;
        if (list is null)
        {
            return (MemberAccessRefusal.ListNotLoaded, null);
        }

        var operations = list.Find(method, endpoint);
        if (operations is null)
        {
            return (MemberAccessRefusal.NotListed, null);
        }

        return operations.Any(o => string.Equals(o, ProjectFeatureGuards.OpenOperation, StringComparison.Ordinal) || access.Has(o))
            ? (null, null)
            : (MemberAccessRefusal.NotGranted, operations);
    }

    // The same body shape TenantContextHelper.RejectRequest writes, with the listed operations added.
    private static Task RejectWithRequiredAccess(HttpContext context, string requiredAccess)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return context.Response.WriteAsync(JsonSerializer.Serialize(new BaseResponse
        {
            IsSuccess = false,
            Errors = new Dictionary<string, string>
            {
                { "Message", RefusalMessage },
                { RequiredAccessField, requiredAccess },
            },
        }));
    }

    private static string RouteOf(Endpoint endpoint) => (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? NoValue;

    private static string ValueOrDash(string? value) => string.IsNullOrWhiteSpace(value) ? NoValue : value;
}
