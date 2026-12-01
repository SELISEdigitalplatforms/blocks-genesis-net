using Blocks.Genesis;
using Blocks.Genesis.DataAccess.Rules;
using Blocks.Genesis.Entities.Os;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace XUnitTest.Entities.Os;

#pragma warning disable CA1707 // same naming as the entity tests around them

/// <summary>
/// Mail project default and shared organization default (blocks-genesis-net#225):
/// MailServerConfiguration.IsProjectFallback and DefaultForOrganizationIds are stored fields that old documents do not have,
/// left out of the document while unset.
/// </summary>
public class MailDefaultFieldsTests
{
    private static T Read<T>(BsonDocument doc) => BsonSerializer.Deserialize<T>(doc);

    private static BsonDocument Write(MailServerConfiguration value) => value.ToBsonDocument();

    // H1
    [Fact]
    public void New_IsProjectFallbackIsFalse() => Assert.False(new MailServerConfiguration().IsProjectFallback);

    // H2
    [Fact]
    public void New_DefaultForOrganizationIdsIsNull() => Assert.Null(new MailServerConfiguration().DefaultForOrganizationIds);

    // H3, example 3
    [Fact]
    public void IsProjectFallbackTrue_WritesElement()
    {
        var doc = Write(new MailServerConfiguration { ItemId = "c3", IsProjectFallback = true });

        Assert.Equal(BsonBoolean.True, doc["IsProjectFallback"]);
    }

    // H4
    [Fact]
    public void StoredIsProjectFallbackTrue_ReadsTrue()
    {
        var doc = new BsonDocument { { "_id", "c1" }, { "Name", "Gmail Test" }, { "IsProjectFallback", true } };

        Assert.True(Read<MailServerConfiguration>(doc).IsProjectFallback);
    }

    // H5, example 4
    [Fact]
    public void DefaultForOrganizationIds_WritesArrayInOrder()
    {
        var doc = Write(new MailServerConfiguration { ItemId = "c4", DefaultForOrganizationIds = ["acme", "globex"] });

        Assert.Equal(new BsonArray { "acme", "globex" }, doc["DefaultForOrganizationIds"]);
    }

    // H5: ids are written exactly as given, with no de-duplication or sorting.
    [Fact]
    public void DefaultForOrganizationIds_WritesDuplicatesAndOrderAsGiven()
    {
        var doc = Write(new MailServerConfiguration { ItemId = "c4", DefaultForOrganizationIds = ["globex", "acme", "globex"] });

        Assert.Equal(new BsonArray { "globex", "acme", "globex" }, doc["DefaultForOrganizationIds"]);
    }

    // H6, example 4
    [Fact]
    public void DefaultForOrganizationIds_RoundTripKeepsOrder()
    {
        var read = Read<MailServerConfiguration>(Write(new MailServerConfiguration { ItemId = "c4", DefaultForOrganizationIds = ["acme", "globex"] }));

        Assert.Equal(["acme", "globex"], read.DefaultForOrganizationIds);
    }

    // H6
    [Fact]
    public void StoredDefaultForOrganizationIds_ReadsSameIdsInOrder()
    {
        var doc = new BsonDocument { { "_id", "c1" }, { "DefaultForOrganizationIds", new BsonArray { "globex", "acme" } } };

        Assert.Equal(["globex", "acme"], Read<MailServerConfiguration>(doc).DefaultForOrganizationIds);
    }

    // Example 6: an empty list is stored as an empty array, not left out.
    [Fact]
    public void EmptyDefaultForOrganizationIds_WritesEmptyArray()
    {
        var doc = Write(new MailServerConfiguration { ItemId = "c6", DefaultForOrganizationIds = [] });

        Assert.Equal(new BsonArray(), doc["DefaultForOrganizationIds"]);
        Assert.Empty(Read<MailServerConfiguration>(doc).DefaultForOrganizationIds!);
    }

    // H7: every existing value survives a round-trip with both new fields set.
    [Fact]
    public void RoundTrip_WithBothFields_KeepsExistingValues()
    {
        var original = new MailServerConfiguration
        {
            ItemId = "c1",
            Name = "Acme SMTP",
            Host = "smtp.example.test",
            Port = 587,
            IsDefault = true,
            IsInbound = true,
            Provider = MailServiceProvider.Office365Smtp,
            IsOrganizationDefault = true,
            AccountPasswordReference = "secret-1",
            ClientSecretReference = "secret-2",
            OrganizationId = "acme",
            IsProjectFallback = true,
            DefaultForOrganizationIds = ["acme", "globex"],
        };

        var read = Read<MailServerConfiguration>(Write(original));

        Assert.Equal(original.Name, read.Name);
        Assert.Equal(original.Host, read.Host);
        Assert.Equal(original.Port, read.Port);
        Assert.Equal(original.IsDefault, read.IsDefault);
        Assert.Equal(original.IsInbound, read.IsInbound);
        Assert.Equal(original.Provider, read.Provider);
        Assert.Equal(original.IsOrganizationDefault, read.IsOrganizationDefault);
        Assert.Equal(original.AccountPasswordReference, read.AccountPasswordReference);
        Assert.Equal(original.ClientSecretReference, read.ClientSecretReference);
        Assert.Equal(original.OrganizationId, read.OrganizationId);
        Assert.True(read.IsProjectFallback);
        Assert.Equal(original.DefaultForOrganizationIds, read.DefaultForOrganizationIds);
    }

    // Example 5
    [Fact]
    public void StoredDocumentWithAllDefaultFlags_ReadsEachFlag()
    {
        var doc = new BsonDocument
        {
            { "_id", "c5" },
            { "IsDefault", false },
            { "IsOrganizationDefault", true },
            { "IsProjectFallback", true },
            { "DefaultForOrganizationIds", new BsonArray { "acme" } },
        };

        var read = Read<MailServerConfiguration>(doc);

        Assert.True(read.IsOrganizationDefault);
        Assert.True(read.IsProjectFallback);
        Assert.Equal(["acme"], read.DefaultForOrganizationIds);
        Assert.False(read.IsDefault);
    }

    // C1, example 1
    [Fact]
    public void OldDocument_ReadsFalseAndNull()
    {
        var doc = new BsonDocument { { "_id", "c1" }, { "Name", "Gmail Test" } };

        var read = Read<MailServerConfiguration>(doc);

        Assert.False(read.IsProjectFallback);
        Assert.Null(read.DefaultForOrganizationIds);
        Assert.Equal("Gmail Test", read.Name);
    }

    // C2, C3, example 2
    [Fact]
    public void Unset_WritesNeitherElement()
    {
        var doc = Write(new MailServerConfiguration { ItemId = "c2" });

        Assert.False(doc.Contains("IsProjectFallback"));
        Assert.False(doc.Contains("DefaultForOrganizationIds"));
    }

    // C2
    [Fact]
    public void IsProjectFallbackFalse_NotWritten()
    {
        var doc = Write(new MailServerConfiguration { ItemId = "c2", IsProjectFallback = false, DefaultForOrganizationIds = ["acme"] });

        Assert.False(doc.Contains("IsProjectFallback"));
        Assert.True(doc.Contains("DefaultForOrganizationIds"));
    }

    // C3
    [Fact]
    public void DefaultForOrganizationIdsNull_NotWritten()
    {
        var doc = Write(new MailServerConfiguration { ItemId = "c2", IsProjectFallback = true, DefaultForOrganizationIds = null });

        Assert.False(doc.Contains("DefaultForOrganizationIds"));
        Assert.True(doc.Contains("IsProjectFallback"));
    }

    // C4
    [Fact]
    public void UnknownElement_Ignored()
    {
        var doc = new BsonDocument { { "_id", "c3" }, { "ProjectDefaultIds", new BsonArray { "x" } }, { "IsProjectFallback", true } };

        Assert.True(Read<MailServerConfiguration>(doc).IsProjectFallback);
    }

    // C5: a consumer still on the previous package (4.6.7 shape, without the new properties) reads documents with the new fields.
    [BsonIgnoreExtraElements]
    private sealed class PreviousMailServerConfiguration : BaseEntity
    {
        public string? Name { get; set; }
        public bool IsDefault { get; set; }
        public bool IsOrganizationDefault { get; set; }
    }

    // C5
    [Fact]
    public void PreviousPackageShape_ReadsDocumentWithNewFields()
    {
        var doc = Write(new MailServerConfiguration
        {
            ItemId = "c1",
            Name = "Acme SMTP",
            IsDefault = false,
            IsOrganizationDefault = true,
            OrganizationId = "acme",
            IsProjectFallback = true,
            DefaultForOrganizationIds = ["acme", "globex"],
        });

        var read = Read<PreviousMailServerConfiguration>(doc);

        Assert.Equal("Acme SMTP", read.Name);
        Assert.False(read.IsDefault);
        Assert.True(read.IsOrganizationDefault);
        Assert.Equal("acme", read.OrganizationId);
    }

    // C6
    [Fact]
    public void ThousandOrganizationIds_RoundTripInOrder()
    {
        var ids = Enumerable.Range(0, 1000).Select(i => $"org-{999 - i:D4}").ToList();

        var read = Read<MailServerConfiguration>(Write(new MailServerConfiguration { ItemId = "c6", DefaultForOrganizationIds = ids }));

        Assert.Equal(ids, read.DefaultForOrganizationIds);
    }

    private static readonly Dictionary<string, BsonValue> Mistyped = new(StringComparer.Ordinal)
    {
        ["string yes"] = new BsonString("yes"),
        ["string true"] = new BsonString("true"),
        ["document"] = new BsonDocument("a", 1),
        ["array of int"] = new BsonArray { 1 },
        ["array of string"] = new BsonArray { "acme" },
        ["date"] = new BsonDateTime(0),
        ["int 1"] = new BsonInt32(1),
        ["int 0"] = new BsonInt32(0),
        ["double"] = new BsonDouble(2.5),
        ["bool"] = BsonBoolean.True,
        ["null"] = BsonNull.Value,
    };

    public static TheoryData<string> MistypedValues()
    {
        var data = new TheoryData<string>();
        foreach (var key in Mistyped.Keys)
            data.Add(key);
        return data;
    }

    // C7: no special handling, so a mistyped flag fails (or converts) exactly as the existing IsDefault does.
    [Theory]
    [MemberData(nameof(MistypedValues))]
    public void MistypedIsProjectFallback_BehavesLikeIsDefault(string value) =>
        Assert.Equal(
            Outcome(new BsonDocument { { "_id", "x" }, { "IsDefault", Mistyped[value] } }, c => c.IsDefault.ToString()),
            Outcome(new BsonDocument { { "_id", "x" }, { "IsProjectFallback", Mistyped[value] } }, c => c.IsProjectFallback.ToString()));

    // C7: a mistyped id list fails (or converts) exactly as the existing string list Tags does.
    [Theory]
    [MemberData(nameof(MistypedValues))]
    public void MistypedDefaultForOrganizationIds_BehavesLikeTags(string value) =>
        Assert.Equal(
            Outcome(new BsonDocument { { "_id", "x" }, { "Tags", Mistyped[value] } }, c => Describe(c.Tags)),
            Outcome(new BsonDocument { { "_id", "x" }, { "DefaultForOrganizationIds", Mistyped[value] } }, c => Describe(c.DefaultForOrganizationIds)));

    private static string Describe(List<string>? ids) => ids is null ? "null" : "[" + string.Join(",", ids) + "]";

    private static string Outcome(BsonDocument doc, Func<MailServerConfiguration, string> value)
    {
        try
        {
            return value(Read<MailServerConfiguration>(doc));
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or BsonSerializationException)
        {
            return "error:" + ex.GetType().Name;
        }
    }

    // C8: neither property has [AllowRules], so both stay closed to validation rules and default values.
    [Theory]
    [InlineData("IsProjectFallback")]
    [InlineData("DefaultForOrganizationIds")]
    public void NewFields_ClosedToRules(string path)
    {
        var rules = SystemSchemaRules.For("MailServerConfiguration")!;

        Assert.Equal(RuleAccess.Allowed, rules.ValidationFor("Name")); // control: the path form resolves an open property
        Assert.Equal(RuleAccess.Blocked, rules.ValidationFor(path));
        Assert.Equal(RuleAccess.Blocked, rules.DefaultFor(path));
    }
}
