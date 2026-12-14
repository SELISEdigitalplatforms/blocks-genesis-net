// Moved from blocks-logic server/Mail.DomainService/Entities/MailBoxEntity.cs (feature/collection-cut working tree, 2026-10-13).
// Same class, collection and field names; no behaviour change (genesis SPEC1 6.4).
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson;
using System.Text.Json.Serialization;

namespace Blocks.Genesis.Entities.Logic;

[MongoDB.Bson.Serialization.Attributes.BsonIgnoreExtraElements] // added: owner 2026-10-13, all package classes ignore unknown fields
public class MailBoxEntity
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

    // Send-attempt metadata (story blocks-os-net-react#373): one row per send attempt, sent or failed. Null members are not
    // written, so rows that leave them unset (SES and inbound rows) keep their bytes, and older documents read them as null.

    /// <summary>Mail id of the send attempt (the id in "Mail id: &lt;id&gt;" of the send response). Null on SES and inbound rows written before #373.</summary>
    [BsonIgnoreIfNull]
    public string? MailId { get; set; }

    /// <summary>Template purpose of the attempt. Metadata only.</summary>
    [BsonIgnoreIfNull]
    public string? Purpose { get; set; }

    /// <summary>Template language of the attempt.</summary>
    [BsonIgnoreIfNull]
    public string? Language { get; set; }

    /// <summary>Provider that handled the attempt, as written by the sender service: the os MailServiceProvider name, for example "Office365Smtp" (also for Graph sends).</summary>
    [BsonIgnoreIfNull]
    public string? Provider { get; set; }

    /// <summary>Safe, constant failure code of a failed attempt (MailFailureCode in blocks-os-net-react); never exception text. Null when sent.</summary>
    [BsonIgnoreIfNull]
    public string? FailureCode { get; set; }

    /// <summary>Correlation id of the send request.</summary>
    [BsonIgnoreIfNull]
    public string? CorrelationId { get; set; }

    /// <summary>True for a test mail. Null on rows written before #373.</summary>
    [BsonIgnoreIfNull]
    public bool? IsTestMail { get; set; }
}
