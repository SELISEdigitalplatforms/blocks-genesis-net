// Moved from blocks-os server/Configuration.DomainService/Mail/Entities/MailServerConfiguration.cs (feature/collection-cut working tree, 2026-10-13).
// Same class, collection and field names; no behaviour change (genesis SPEC1 6.4).
using Blocks.Genesis;
using MongoDB.Bson.Serialization.Attributes;
using Blocks.Genesis.DataAccess.Rules;

namespace Blocks.Genesis.Entities.Os;

[BsonIgnoreExtraElements]
[SystemSchemaRules(RuleLevel.Warned)]
public class MailServerConfiguration : BaseEntity
{
    [AllowRules(Validation = RuleAccess.Allowed)]
    public string Name { get; set; }
    public string Host { get; set; }
    public int Port { get; set; }
    public bool EnableSSL { get; set; }
    [AllowRules(Validation = RuleAccess.Allowed)]
    public string SenderName { get; set; }
    [AllowRules(Validation = RuleAccess.Warned)]
    public string SenderAddress { get; set; }
    public string SenderUserName { get; set; }
    public string AccountPassword { get; set; }
    public bool UseDefaultCredentials { get; set; }
    public SmtpClient SmtpClient { get; set; } = SmtpClient.Default;
    public bool IsDefault { get; set; }
    public bool IsInbound { get; set; }
    public MailServiceProvider Provider { get; set; }
    public bool IsEnableSnsConfiguration { get; set; } = false;

    // The fields below are additive. Documents written before they existed deserialize with
    // AuthenticationType = Password and SecurityMode = Legacy — the zero values — and null
    // OAuth fields, which is exactly the pre-change behaviour. There is no migration.

    public MailAuthenticationType AuthenticationType { get; set; }

    public MailSecurityMode SecurityMode { get; set; }

    /// <summary>The Microsoft Entra tenant id, not the Blocks tenant id.</summary>
    public string? TenantId { get; set; }

    public string? ClientId { get; set; }

    /// <summary>
    /// The Blocks Secrets id of the OAuth client secret. An opaque reference — the plaintext
    /// is never stored here, and this field is excluded from every API response so a browser
    /// cannot address the secret directly.
    /// </summary>
    public string? ClientSecretReference { get; set; }

    /// <summary>
    /// The Blocks Secrets id of the account password. When set, the password lives in the secret
    /// store and <see cref="AccountPassword"/> is empty; when null (every configuration saved before
    /// this field existed), <see cref="AccountPassword"/> holds the plaintext. Not stored when null.
    /// </summary>
    [BsonIgnoreIfNull]
    public string? AccountPasswordReference { get; set; }

    [AllowRules(Validation = RuleAccess.Warned)]
    public string? MailboxAddress { get; set; }

    /// <summary>
    /// True for the configuration an organization uses when a template names none. At most one per
    /// organization (enforced by blocks-os). Documents saved before this field existed read as false.
    /// </summary>
    public bool IsOrganizationDefault { get; set; }

    /// <summary>
    /// True for the one Default-organization configuration a project picked as its project default: it sends
    /// mail when neither the template nor the sending organization names one, before the platform record
    /// (<see cref="IsDefault"/>). At most one per project (enforced by blocks-os-net-react). Stored only when
    /// true, so documents without it read as false.
    /// </summary>
    [BsonIgnoreIfDefault]
    public bool IsProjectFallback { get; set; }

    /// <summary>
    /// The organization ids that use this Default-organization configuration as their organization default
    /// (enforced by blocks-os-net-react). Stored whenever not null, in the given order, with no de-duplication
    /// or sorting; an empty list is stored as an empty array. Documents without it read as null.
    /// </summary>
    [BsonIgnoreIfNull]
    public List<string>? DefaultForOrganizationIds { get; set; }
}

/// <summary>
/// The SMTP/mail transport implementation used to deliver outgoing mail.
/// </summary>
public enum SmtpClient
{
    /// <summary>Use the platform default SMTP transport.</summary>
    Default = 0,

    /// <summary>Use Microsoft Graph as the mail transport (recommended for Microsoft 365 tenants).</summary>
    MsGraph = 1,

    /// <summary>Use the MailKit SMTP client (recommended for non-Microsoft providers).</summary>
    MsMailKit = 2,
}
