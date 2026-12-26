#pragma warning disable CA1707, CA2007 // test naming and await style, as the tests next to this file
using Blocks.Genesis;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using static XUnitTest.MemberAccessChecks.FakeRowReader;
using Access = Blocks.Genesis.MemberAccess;

namespace XUnitTest.MemberAccessChecks;

/// <summary>Spec 6.3: membership rows to <see cref="Access"/>.</summary>
public class MemberAccessRulesTests
{
    [Fact]
    public void ConfirmedMember_HoldsExactlyTheGrantedOperations()
    {
        var access = Access.FromRows([Member("secrets::view", "users::view")]);

        Assert.True(access.IsMember);
        Assert.False(access.IsOwner);
        Assert.False(access.IsFull);
        Assert.True(access.Has("secrets::view"));
        Assert.False(access.Has("secrets::reveal"));
        Assert.False(access.Has("Secrets::View")); // operations are case sensitive
        Assert.False(access.Has(string.Empty));
        Assert.Equal(["secrets::view", "users::view"], access.Operations.OrderBy(o => o, StringComparer.Ordinal));
    }

    // H3, example 4: the creator is owner with full access even without grants.
    [Fact]
    public void Creator_IsOwnerWithFullAccess()
    {
        var access = Access.FromRows([Owner()]);

        Assert.True(access.IsMember);
        Assert.True(access.IsOwner);
        Assert.True(access.IsFull);
        Assert.True(access.Has("anything::at-all"));
    }

    // H4
    [Fact]
    public void StarGrant_IsFullAccessWithoutBeingOwner()
    {
        var access = Access.FromRows([Member("*")]);

        Assert.True(access.IsFull);
        Assert.False(access.IsOwner);
        Assert.True(access.Has("secrets::reveal"));
    }

    // C4, example 5: no accepted row means no access, whatever the grants say.
    [Fact]
    public void NotAcceptedRow_IsNotAMemberWhateverTheGrants()
    {
        var access = Access.FromRows([Invited("*", "secrets::view")]);

        Assert.False(access.IsMember);
        Assert.False(access.IsFull);
        Assert.False(access.Has("secrets::view"));
        Assert.Empty(access.Operations);
    }

    [Fact]
    public void NoRows_IsNotAMember()
    {
        Assert.Same(Access.NotMember, Access.FromRows([]));
        Assert.False(Access.NotMember.IsMember);
    }

    // Several member rows: owner if any says so, union of the grants of member rows only.
    [Fact]
    public void SeveralRows_CombineMemberRowsOnly()
    {
        var access = Access.FromRows([Member("secrets::view"), Member("users::view"), Invited("*")]);

        Assert.True(access.IsMember);
        Assert.False(access.IsFull);
        Assert.True(access.Has("secrets::view"));
        Assert.True(access.Has("users::view"));

        Assert.True(Access.FromRows([Member("a::b"), Owner()]).IsOwner);
    }

    // C9: a grant nobody lists is simply never asked for.
    [Fact]
    public void UnknownGrant_IsIgnored()
    {
        var access = Access.FromRows([Member("not-a-feature::whatever", "", "  ")]);

        Assert.True(access.IsMember);
        Assert.False(access.Has("secrets::view"));
        Assert.Equal(["not-a-feature::whatever"], access.Operations);
    }

    [Fact]
    public void Constructor_IgnoresOwnerAndGrantsOfANonMember()
    {
        var access = new Access(isMember: false, isOwner: true, operations: ["*"]);

        Assert.False(access.IsOwner);
        Assert.False(access.IsFull);
        Assert.Empty(access.Operations);
        Assert.Throws<ArgumentNullException>(() => Access.FromRows(null!));
    }

    // Missing fields read as false and as an empty list; wrong types too.
    [Fact]
    public void ToRow_ReadsMissingAndWrongTypedFieldsAsFalseAndEmpty()
    {
        var empty = MongoMemberRowReader.ToRow(new BsonDocument());
        Assert.False(empty.IsCreator);
        Assert.False(empty.IsInvitationConfirmed);
        Assert.Empty(empty.FeatureGrants);

        var odd = MongoMemberRowReader.ToRow(new BsonDocument
        {
            { "IsCreator", "true" },
            { "IsInvitationConfirmed", BsonNull.Value },
            { "FeatureGrants", new BsonArray { "secrets::view", 5, BsonNull.Value } },
        });
        Assert.False(odd.IsCreator);
        Assert.False(odd.IsInvitationConfirmed);
        Assert.Equal(["secrets::view"], odd.FeatureGrants);

        var full = MongoMemberRowReader.ToRow(new BsonDocument
        {
            { "IsCreator", true },
            { "IsInvitationConfirmed", true },
            { "FeatureGrants", "*" },
        });
        Assert.True(full.IsCreator);
        Assert.True(full.IsInvitationConfirmed);
        Assert.Empty(full.FeatureGrants);
    }

    [Fact]
    public void MongoReader_RejectsNullDependencies()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoMemberRowReader(null!, Mock.Of<IBlocksSecret>()));
        Assert.Throws<ArgumentNullException>(() => new MongoMemberRowReader(Mock.Of<IDbContextProvider>(), null!));
    }

    // The root ProjectPeoples rows of one person and environment, against the local MongoDB.
    [Fact]
    [Trait("Category", "Integration")]
    public async Task MongoReader_ReadsOnlyThePersonsRowsInTheEnvironment_FromTheRootDatabase()
    {
        const string connection = "mongodb://127.0.0.1:27017";
        var databaseName = "member-access-" + Guid.NewGuid().ToString("N");
        var client = new MongoClient(connection);
        var database = client.GetDatabase(databaseName);
        try
        {
            await database.GetCollection<BsonDocument>("ProjectPeoples").InsertManyAsync(
            [
                new BsonDocument { { "UserId", "u1" }, { "TenantId", "t-prod" }, { "IsInvitationConfirmed", true }, { "FeatureGrants", new BsonArray { "secrets::view" } }, { "Email", "x" } },
                new BsonDocument { { "UserId", "u1" }, { "TenantId", "t-prod" }, { "IsCreator", false } },
                new BsonDocument { { "UserId", "u1" }, { "TenantId", "t-other" }, { "IsCreator", true } },
                new BsonDocument { { "UserId", "u2" }, { "TenantId", "t-prod" }, { "IsCreator", true } },
            ]);

            var provider = new Mock<IDbContextProvider>();
            provider.Setup(p => p.GetDatabase(connection, databaseName, false)).Returns(database);
            var secret = Mock.Of<IBlocksSecret>(s => s.DatabaseConnectionString == connection && s.RootDatabaseName == databaseName);

            var rows = await new MongoMemberRowReader(provider.Object, secret).ReadAsync("t-prod", "u1", CancellationToken.None);

            Assert.Equal(2, rows.Count);
            var access = Access.FromRows(rows);
            Assert.True(access.IsMember);
            Assert.False(access.IsOwner);
            Assert.Equal(["secrets::view"], access.Operations);
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName);
        }
    }
}
