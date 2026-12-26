using MongoDB.Bson;
using MongoDB.Driver;

namespace Blocks.Genesis;

/// <summary>Reads a person's <c>ProjectPeoples</c> rows for one environment.</summary>
internal interface IMemberRowReader
{
    Task<IReadOnlyList<MemberRow>> ReadAsync(string tenantId, string userId, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the root collection <c>ProjectPeoples</c> (written only by blocks-os), with only the fields the check needs.
/// </summary>
internal sealed class MongoMemberRowReader : IMemberRowReader
{
    internal const string CollectionName = "ProjectPeoples";

    private static readonly ProjectionDefinition<BsonDocument> _projection = Builders<BsonDocument>.Projection
        .Include(nameof(MemberRow.IsCreator))
        .Include(nameof(MemberRow.IsInvitationConfirmed))
        .Include(nameof(MemberRow.FeatureGrants))
        .Exclude("_id");

    private readonly IDbContextProvider _dbContextProvider;
    private readonly IBlocksSecret _blocksSecret;

    public MongoMemberRowReader(IDbContextProvider dbContextProvider, IBlocksSecret blocksSecret)
    {
        _dbContextProvider = dbContextProvider ?? throw new ArgumentNullException(nameof(dbContextProvider));
        _blocksSecret = blocksSecret ?? throw new ArgumentNullException(nameof(blocksSecret));
    }

    public async Task<IReadOnlyList<MemberRow>> ReadAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        var filter = Builders<BsonDocument>.Filter.Eq("UserId", userId) & Builders<BsonDocument>.Filter.Eq("TenantId", tenantId);
        var documents = await _dbContextProvider
            .GetDatabase(_blocksSecret.DatabaseConnectionString, _blocksSecret.RootDatabaseName)
            .GetCollection<BsonDocument>(CollectionName)
            .Find(filter)
            .Project(_projection)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return documents.Select(ToRow).ToList();
    }

    internal static MemberRow ToRow(BsonDocument document) => new(
        IsTrue(document, nameof(MemberRow.IsCreator)),
        IsTrue(document, nameof(MemberRow.IsInvitationConfirmed)),
        Strings(document, nameof(MemberRow.FeatureGrants)));

    // Missing, null or not a boolean: false.
    private static bool IsTrue(BsonDocument document, string name) =>
        document.TryGetValue(name, out var value) && value.IsBoolean && value.AsBoolean;

    // Missing, null or not an array: empty. Non-string items are skipped.
    private static List<string> Strings(BsonDocument document, string name) =>
        document.TryGetValue(name, out var value) && value.IsBsonArray
            ? value.AsBsonArray.Where(v => v.IsString).Select(v => v.AsString).ToList()
            : [];
}
