using Microsoft.Extensions.Logging;

namespace Blocks.Genesis;

/// <summary>
/// The log lines of the member access check. None carries a token, a query string, an email or a request body.
/// </summary>
internal static partial class MemberAccessLog
{
    [LoggerMessage(EventId = 8301, Level = LogLevel.Warning,
        Message = "Member access {Outcome}: {Method} {Route} ({Endpoint}). Reason={Reason} RequiredAccess={RequiredAccess} TenantId={TenantId} UserId={UserId}")]
    public static partial void Refusal(
        ILogger logger,
        string outcome,
        string method,
        string route,
        string endpoint,
        MemberAccessRefusal reason,
        string requiredAccess,
        string tenantId,
        string userId);

    [LoggerMessage(EventId = 8302, Level = LogLevel.Information,
        Message = "Member access mode resolved. Mode={Mode} Source={Source}")]
    public static partial void ModeResolved(ILogger logger, MemberAccessMode mode, string source);

    [LoggerMessage(EventId = 8303, Level = LogLevel.Warning,
        Message = "Member access mode from {Name} is not Off, Audit or Enforce; using Off.")]
    public static partial void InvalidMode(ILogger logger, string name);

    /// <summary>Found: Information. Missing: Warning.</summary>
    [LoggerMessage(EventId = 8304,
        Message = "Member access endpoint list {State} under key {Key}. Entries={Entries} KeepsLastGoodCopy={KeepsLastGoodCopy}")]
    public static partial void ListState(ILogger logger, LogLevel level, string state, string key, int entries, bool keepsLastGoodCopy);

    public static void ListFound(ILogger logger, string key, int entries) =>
        ListState(logger, LogLevel.Information, "found", key, entries, keepsLastGoodCopy: false);

    public static void ListMissing(ILogger logger, string key, bool keepsLastGoodCopy) =>
        ListState(logger, LogLevel.Warning, "missing", key, 0, keepsLastGoodCopy);

    [LoggerMessage(EventId = 8305, Level = LogLevel.Warning,
        Message = "Member access: endpoint {Endpoint} is not in the list, so members without full access are refused. Add the entry \"{Entry}\".")]
    public static partial void EndpointNotListed(ILogger logger, string endpoint, string entry);

    [LoggerMessage(EventId = 8306, Level = LogLevel.Information,
        Message = "Member access: list entry \"{Entry}\" matches no endpoint of this service.")]
    public static partial void EntryUnmatched(ILogger logger, string entry);

    [LoggerMessage(EventId = 8307, Level = LogLevel.Error,
        Message = "Member access: the membership could not be read ({ErrorType}). Outcome={Outcome} Method={Method} Route={Route} TenantId={TenantId} UserId={UserId}")]
    public static partial void MembershipReadFailed(
        ILogger logger,
        string errorType,
        string outcome,
        string method,
        string route,
        string tenantId,
        string userId);

    [LoggerMessage(EventId = 8308, Level = LogLevel.Warning,
        Message = "Member access endpoint list under key {Key} could not be read or parsed ({ErrorType}). KeepsLastGoodCopy={KeepsLastGoodCopy}")]
    public static partial void ListReadFailed(ILogger logger, string key, string errorType, bool keepsLastGoodCopy);
}

/// <summary>Why the member access check refuses a request.</summary>
internal enum MemberAccessRefusal
{
    /// <summary>No accepted membership row, or the session has no user id or no tenant id.</summary>
    NotMember,

    /// <summary>The endpoint is not in the list, and the member has no full access.</summary>
    NotListed,

    /// <summary>No list has been read yet, and the member has no full access.</summary>
    ListNotLoaded,

    /// <summary>The member holds none of the operations listed for the endpoint.</summary>
    NotGranted,
}
