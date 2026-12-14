using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Blocks.Genesis.Entities.Logic;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace XUnitTest.Entities.Logic;

/// <summary>
/// MailStatus.Failed and the nullable send-attempt fields on MailBoxEntity (blocks-genesis-net#236, story
/// blocks-os-net-react#373 S1). The golden-byte, class-map and catalog theories in LogicEntitiesTests cover the
/// changed filled hash; these pin the enum values, the new members' shape and old/new document compatibility.
/// </summary>
public class MailBoxEntityAttemptFieldsTests
{
    private static readonly string[] OldStatusNames = ["Sent", "Delivered", "Bounced", "Complained", "Rejected", "Received", "Unknown"];

    private static readonly string[] ExistingMembers =
        ["ItemId", "MessageId", "MailServerConfigurationId", "Subject", "From", "To", "Body", "Status", "Error", "Date", "RawMime", "IsInbound"];

    private static readonly string[] AttemptStringFields = ["MailId", "Purpose", "Language", "Provider", "FailureCode", "CorrelationId"];

    private static readonly string[] AttemptFields = [.. AttemptStringFields, "IsTestMail"];

    private static readonly DateTime FixedDate = new(2026, 12, 14, 6, 9, 0, DateTimeKind.Utc);

    private static PropertyInfo Member(string name) => typeof(MailBoxEntity).GetProperty(name)!;

    // E1: a failed Office 365 attempt as S3 is expected to write it (metadata only, no Body or RawMime).
    private static MailBoxEntity FailedAttempt() => new()
    {
        ItemId = "i1",
        MessageId = "m1",
        Subject = "s",
        From = "f",
        To = "t",
        Status = MailStatus.Failed,
        Date = FixedDate,
        MailId = "b02374af-2188-40fe-a9db-492545914f49",
        Purpose = "password-reset",
        Language = "template-language",
        Provider = "Office365Smtp",
        FailureCode = "O365_TOKEN_ACQUISITION_FAILED",
        CorrelationId = "c1",
        IsTestMail = false,
    };

    [Fact]
    public void MailStatusFailedAppendedExistingValuesUnchanged()
    {
        // H1, C2, C3 (E5): appended as the last member, exactly eight members, the old ones keep 0..6.
        Assert.Equal([.. OldStatusNames, "Failed"], Enum.GetNames<MailStatus>());
        Assert.Equal(Enumerable.Range(0, 8), Enum.GetValues<MailStatus>().Select(s => (int)s));
        Assert.Equal(7, (int)MailStatus.Failed);
        for (var i = 0; i < OldStatusNames.Length; i++)
        {
            Assert.True(Enum.TryParse<MailStatus>(OldStatusNames[i], out var old));
            Assert.Equal(i, (int)old);
        }

        // H5 (E6): the call the os mailbox filters make.
        Assert.True(Enum.TryParse<MailStatus>("failed", ignoreCase: true, out var parsed));
        Assert.Equal(MailStatus.Failed, parsed);
    }

    [Fact]
    public void FailedStatusStoredAsBsonStringAndReadBack()
    {
        // H2, H3 (E1).
        var doc = FailedAttempt().ToBsonDocument();
        Assert.Equal(new BsonString("Failed"), doc["Status"]);
        Assert.Equal(MailStatus.Failed, BsonSerializer.Deserialize<MailBoxEntity>(doc).Status);

        var stored = new BsonDocument { { "_id", "i2" }, { "Status", "Failed" } };
        Assert.Equal(MailStatus.Failed, BsonSerializer.Deserialize<MailBoxEntity>(stored).Status);
    }

    [Fact]
    public void FailedStatusJsonAsString()
    {
        // H4 (E4).
        var json = JsonSerializer.Serialize(new MailBoxEntity { Status = MailStatus.Failed, FailureCode = "SMTP_AUTH_FAILED", IsTestMail = true });
        Assert.Contains("\"Status\":\"Failed\"", json, StringComparison.Ordinal);
        Assert.Contains("\"FailureCode\":\"SMTP_AUTH_FAILED\"", json, StringComparison.Ordinal);
        Assert.Contains("\"IsTestMail\":true", json, StringComparison.Ordinal);

        var back = JsonSerializer.Deserialize<MailBoxEntity>(json)!;
        Assert.Equal(MailStatus.Failed, back.Status);
        Assert.Equal("SMTP_AUTH_FAILED", back.FailureCode);
        Assert.True(back.IsTestMail);
    }

    [Fact]
    public void AttemptFieldsExactPropertiesTypesAndIgnoreIfNull()
    {
        // H6, C7, C8: 12 existing + 7 new public members, nothing else; the existing ones keep type, annotation and attributes.
        var type = typeof(MailBoxEntity);
        var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).ToDictionary(p => p.Name);
        Assert.Equal(ExistingMembers.Concat(AttemptFields).Order(StringComparer.Ordinal), props.Keys.Order(StringComparer.Ordinal));

        var nullability = new NullabilityInfoContext();
        foreach (var name in AttemptFields)
        {
            var p = props[name];
            Assert.Equal(name == "IsTestMail" ? typeof(bool?) : typeof(string), p.PropertyType);
            Assert.True(p.GetMethod!.IsPublic && p.SetMethod!.IsPublic, name);
            Assert.Equal(NullabilityState.Nullable, nullability.Create(p).ReadState);
            // Exactly [BsonIgnoreIfNull]: no element rename, representation or JSON attribute (compiler-emitted attributes aside).
            Assert.Equal([typeof(BsonIgnoreIfNullAttribute)],
                p.GetCustomAttributes(true).Select(a => a.GetType()).Where(t => t.Namespace != "System.Runtime.CompilerServices"));
        }
        Assert.All(AttemptFields, name => Assert.Null(props[name].GetValue(new MailBoxEntity())));

        var existingTypes = new Dictionary<string, Type>
        {
            ["ItemId"] = typeof(string), ["MessageId"] = typeof(string), ["MailServerConfigurationId"] = typeof(string),
            ["Subject"] = typeof(string), ["From"] = typeof(string), ["To"] = typeof(string), ["Body"] = typeof(string),
            ["Status"] = typeof(MailStatus), ["Error"] = typeof(string), ["Date"] = typeof(DateTime), ["RawMime"] = typeof(string),
            ["IsInbound"] = typeof(bool),
        };
        Assert.All(existingTypes, e => Assert.Equal(e.Value, props[e.Key].PropertyType));
        Assert.All(existingTypes.Keys.Where(n => props[n].PropertyType == typeof(string)), n => Assert.Equal(
            n == "MailServerConfigurationId" ? NullabilityState.Nullable : NullabilityState.NotNull, nullability.Create(props[n]).ReadState));
        Assert.All(ExistingMembers, n => Assert.Null(props[n].GetCustomAttribute<BsonIgnoreIfNullAttribute>()));
        Assert.NotNull(props["ItemId"].GetCustomAttribute<BsonIdAttribute>());
        Assert.Equal(BsonType.String, props["Status"].GetCustomAttribute<BsonRepresentationAttribute>()!.Representation);
        Assert.Equal(typeof(JsonStringEnumConverter), props["Status"].GetCustomAttribute<JsonConverterAttribute>()!.ConverterType);
        Assert.Equal(string.Empty, new MailBoxEntity().MailServerConfigurationId);
        Assert.NotNull(type.GetCustomAttribute<BsonIgnoreExtraElementsAttribute>());
    }

    [Fact]
    public void AttemptFieldsRoundTripEmptyAndFalseKeptNullOmitted()
    {
        // H7 (E1): stored under the property names and read back unchanged.
        var row = FailedAttempt();
        var doc = row.ToBsonDocument();
        Assert.All(AttemptStringFields, n => Assert.Equal(new BsonString((string)Member(n).GetValue(row)!), doc[n]));
        Assert.Equal(BsonBoolean.False, doc["IsTestMail"]);
        var back = BsonSerializer.Deserialize<MailBoxEntity>(doc);
        Assert.All(AttemptFields, n => Assert.Equal(Member(n).GetValue(row), Member(n).GetValue(back)));
        Assert.Equal(doc, back.ToBsonDocument());

        // H9, C9 (E9): true and false are stored and read back; only null is omitted.
        foreach (var flag in new[] { true, false })
        {
            var flagged = new MailBoxEntity { IsTestMail = flag }.ToBsonDocument();
            Assert.Equal(BsonBoolean.Create(flag), flagged["IsTestMail"]);
            Assert.Equal(flag, BsonSerializer.Deserialize<MailBoxEntity>(flagged).IsTestMail);
        }
        Assert.False(new MailBoxEntity { IsTestMail = null }.ToBsonDocument().Contains("IsTestMail"));

        // C9, C10: an empty string is stored, and any text comes back verbatim (Genesis does not trim, map or validate).
        foreach (var value in new[] { string.Empty, "  Mixed-Case value\twith \"quotes\", <b>markup</b> & a trailing space " })
        {
            var entity = new MailBoxEntity();
            foreach (var n in AttemptStringFields) Member(n).SetValue(entity, value);
            var stored = entity.ToBsonDocument();
            Assert.All(AttemptStringFields, n => Assert.Equal(new BsonString(value), stored[n]));
            var read = BsonSerializer.Deserialize<MailBoxEntity>(stored);
            Assert.All(AttemptStringFields, n => Assert.Equal(value, Member(n).GetValue(read)));
        }
    }

    [Fact]
    public void UnsetAttemptFieldsWriteTheSameBytesAsThePreChangeClass()
    {
        // The test-local copy really is the pre-change shape: with the old last enum value it gives the old filled hash.
        var pre = (PreAttemptMailBoxEntity)EntitySamples.Filled(typeof(PreAttemptMailBoxEntity));
        pre.Status = MailStatus.Unknown;
        Assert.Equal("5A4B760AFEACA87D70EEF6721CC43B81", EntityAssertions.Hash(EntitySamples.ToBson(pre, typeof(PreAttemptMailBoxEntity))));

        // C1 (E3): the new class with the seven members left null writes exactly those bytes.
        var current = (MailBoxEntity)EntitySamples.Filled(typeof(MailBoxEntity));
        foreach (var n in AttemptFields) Member(n).SetValue(current, null);
        current.Status = MailStatus.Unknown;
        Assert.Equal(EntitySamples.ToBson(pre, typeof(PreAttemptMailBoxEntity)), EntitySamples.ToBson(current, typeof(MailBoxEntity)));

        var minimal = new MailBoxEntity { ItemId = "i1", Status = MailStatus.Sent };
        Assert.All(AttemptFields, n => Assert.False(minimal.ToBsonDocument().Contains(n)));
        Assert.Equal(new PreAttemptMailBoxEntity { ItemId = "i1", Status = MailStatus.Sent }.ToBson(), minimal.ToBson());

        Assert.Equal(EntitySamples.DefaultBson(typeof(PreAttemptMailBoxEntity)), EntitySamples.DefaultBson(typeof(MailBoxEntity)));
        Assert.Equal(EntitySamples.NullBson(typeof(PreAttemptMailBoxEntity)), EntitySamples.NullBson(typeof(MailBoxEntity)));
        Assert.Equal("7F36D7AD537519D477648E7D37EB3B36", EntityAssertions.Hash(EntitySamples.DefaultBson(typeof(MailBoxEntity))));
        Assert.Equal("834331064FA32D1991F29812F653C62C", EntityAssertions.Hash(EntitySamples.NullBson(typeof(MailBoxEntity))));
    }

    [Fact]
    public void OldDocumentReadsAttemptFieldsAsNull()
    {
        // H8 (E2): an SES or inbound row written before the change.
        var pre = (PreAttemptMailBoxEntity)EntitySamples.Filled(typeof(PreAttemptMailBoxEntity));
        pre.Status = MailStatus.Delivered;
        var doc = pre.ToBsonDocument();
        Assert.All(AttemptFields, n => Assert.False(doc.Contains(n)));

        var read = BsonSerializer.Deserialize<MailBoxEntity>(doc);
        Assert.Equal(MailStatus.Delivered, read.Status);
        Assert.All(AttemptFields, n => Assert.Null(Member(n).GetValue(read)));
        Assert.Equal(
            (pre.ItemId, pre.MessageId, pre.MailServerConfigurationId, pre.Subject, pre.From, pre.To, pre.Body, pre.Error, pre.Date, pre.RawMime, pre.IsInbound),
            (read.ItemId, read.MessageId, read.MailServerConfigurationId, read.Subject, read.From, read.To, read.Body, read.Error, read.Date, read.RawMime, read.IsInbound));
        Assert.Equal("Subject-value", read.Subject);
    }

    [Fact]
    public void NewDocumentReadsIntoThePreChangeClass()
    {
        // C5 (E8): an older package ignores the attempt fields and any unknown element, as long as Status is an old name.
        var doc = ((MailBoxEntity)EntitySamples.Filled(typeof(MailBoxEntity))).ToBsonDocument();
        Assert.All(AttemptFields, n => Assert.True(doc.Contains(n)));
        doc["Status"] = "Delivered";
        doc["SomeFieldNobodyKnows"] = 42;

        PreAttemptMailBoxEntity? read = null;
        Assert.Null(Record.Exception(() => read = BsonSerializer.Deserialize<PreAttemptMailBoxEntity>(doc)));
        Assert.Equal("Subject-value", read!.Subject);
        Assert.Equal(MailStatus.Delivered, read.Status);
    }

    [Fact]
    public void FailedStatusOlderReaderThrows()
    {
        // C6 (E7): a reader built against a package without Failed cannot read a Failed row. S3 bumps before it writes one.
        var doc = ((MailBoxEntity)EntitySamples.Filled(typeof(MailBoxEntity))).ToBsonDocument();
        Assert.Equal(new BsonString("Failed"), doc["Status"]);
        Assert.ThrowsAny<Exception>(() => BsonSerializer.Deserialize<PreFailedMailBoxEntity>(doc));

        // The same older reader is fine with an old status name.
        doc["Status"] = "Delivered";
        Assert.Equal(PreFailedMailStatus.Delivered, BsonSerializer.Deserialize<PreFailedMailBoxEntity>(doc).Status);
    }

    // The copies below keep the original's nullability annotations; their CS8618 warnings would only repeat MailBoxEntity's.
#nullable disable warnings

    /// <summary>MailBoxEntity as it was before #373 (dev @ 8fb0a6f3): an older package reading a newer document.</summary>
    [BsonIgnoreExtraElements]
    public class PreAttemptMailBoxEntity
    {
        [BsonId]
        public string ItemId { get; set; }
        public string MessageId { get; set; }
        public string? MailServerConfigurationId { get; set; } = String.Empty;
        public string Subject { get; set; }
        public string From { get; set; }
        public string To { get; set; }
        public string Body { get; set; }

        [BsonRepresentation(BsonType.String)]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public MailStatus Status { get; set; }

        public string Error { get; set; }
        public DateTime Date { get; set; }
        public string RawMime { get; set; }
        public bool IsInbound { get; set; }
    }

    /// <summary>MailStatus as it was before #373 (dev @ 8fb0a6f3), without Failed.</summary>
    public enum PreFailedMailStatus
    {
        Sent,
        Delivered,
        Bounced,
        Complained,
        Rejected,
        Received,
        Unknown
    }

    /// <summary>PreAttemptMailBoxEntity with the pre-#373 status enum: the reader of a package at or below 4.7.0.</summary>
    [BsonIgnoreExtraElements]
    public class PreFailedMailBoxEntity
    {
        [BsonId]
        public string ItemId { get; set; }
        public string MessageId { get; set; }
        public string? MailServerConfigurationId { get; set; } = String.Empty;
        public string Subject { get; set; }
        public string From { get; set; }
        public string To { get; set; }
        public string Body { get; set; }

        [BsonRepresentation(BsonType.String)]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public PreFailedMailStatus Status { get; set; }

        public string Error { get; set; }
        public DateTime Date { get; set; }
        public string RawMime { get; set; }
        public bool IsInbound { get; set; }
    }

#nullable restore warnings
}
