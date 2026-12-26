namespace Blocks.Genesis;

/// <summary>
/// Answers "what may this person do in this environment", from the person's <c>ProjectPeoples</c> rows in the root
/// database.
/// </summary>
/// <remarks>
/// Registered for every service, whatever <see cref="MemberAccessSettings.Mode"/> says. Member answers are cached for
/// 30 seconds in the process (at most 10,000 people and environments, the oldest dropped first) and parallel cold reads
/// of the same person and environment share one database read. "No row" and "not accepted" are never cached, and a read
/// that fails throws and caches nothing.
/// </remarks>
public interface IMemberAccess
{
    /// <summary>
    /// The access of <paramref name="userId"/> in the environment <paramref name="tenantId"/>.
    /// </summary>
    /// <param name="tenantId">The environment (the session's tenant id).</param>
    /// <param name="userId">The console user.</param>
    /// <param name="fresh">Skip the cache and read the row now; the result is then cached as usual.</param>
    /// <param name="cancellationToken">Stops waiting for the answer.</param>
    /// <returns>A non-member answer when either id is blank or no accepted row exists.</returns>
    Task<MemberAccess> GetAsync(string tenantId, string userId, bool fresh = false, CancellationToken cancellationToken = default);
}

/// <summary>
/// What one person may do in one environment.
/// </summary>
/// <remarks>
/// A member has a row with <c>IsCreator</c> or <c>IsInvitationConfirmed</c> set. An owner is a member with
/// <c>IsCreator</c>. Full access is an owner, or a member whose <c>FeatureGrants</c> hold <c>*</c>. A person who is not a
/// member holds nothing, whatever the rows' grants say.
/// </remarks>
public sealed class MemberAccess
{
    /// <summary>The grant that stands for every operation.</summary>
    public const string AllOperations = "*";

    private readonly HashSet<string> _operations;

    /// <summary>Creates an answer. <paramref name="operations"/> count only when <paramref name="isMember"/> is true.</summary>
    public MemberAccess(bool isMember, bool isOwner, IEnumerable<string>? operations)
    {
        IsMember = isMember;
        IsOwner = isMember && isOwner;
        _operations = isMember && operations is not null
            ? operations.Where(o => !string.IsNullOrWhiteSpace(o)).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        IsFull = IsOwner || _operations.Contains(AllOperations);
    }

    /// <summary>A person with no accepted row in the environment.</summary>
    public static MemberAccess NotMember { get; } = new(false, false, null);

    /// <summary>The person has an accepted row (creator, or invitation confirmed) in the environment.</summary>
    public bool IsMember { get; }

    /// <summary>The person created the environment's project.</summary>
    public bool IsOwner { get; }

    /// <summary>Owner, or grants holding <c>*</c>: every operation is allowed.</summary>
    public bool IsFull { get; }

    /// <summary>The operations granted (for example <c>secrets::view</c>), the union over the person's member rows.</summary>
    public IReadOnlyCollection<string> Operations => _operations;

    /// <summary>True when the person has full access or holds exactly <paramref name="operation"/> (case sensitive).</summary>
    public bool Has(string operation) =>
        IsFull || (!string.IsNullOrEmpty(operation) && _operations.Contains(operation));

    /// <summary>Combines a person's rows for one environment: owner if any member row says so, the grants of all member rows.</summary>
    internal static MemberAccess FromRows(IEnumerable<MemberRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var members = rows.Where(r => r.IsCreator || r.IsInvitationConfirmed).ToList();
        if (members.Count == 0)
        {
            return NotMember;
        }

        return new MemberAccess(
            isMember: true,
            isOwner: members.Exists(r => r.IsCreator),
            operations: members.SelectMany(r => r.FeatureGrants));
    }
}

/// <summary>The fields of one <c>ProjectPeoples</c> row the check reads. Missing fields read as false and empty.</summary>
internal sealed record MemberRow(bool IsCreator, bool IsInvitationConfirmed, IReadOnlyList<string> FeatureGrants);
