using MongoDB.Bson.Serialization.Attributes;

namespace Blocks.Genesis;

/// <summary>
/// The endpoint list of one service, stored as a single value in the root key-value store under
/// <c>project-feature-guards:{ServiceName}</c> (see <see cref="Key"/>). Readable with
/// <see cref="IKeyValueStore.GetAsync{T}"/> and <c>impersonated: false</c>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Features"/> describes what an owner can grant; Genesis does not use it to decide. <see cref="Endpoints"/>
/// maps an endpoint to the operations that open it (any one is enough; <c>open</c> means every member). A key is either a
/// <c>[ProtectedEndPoint]</c> name, or a route entry <c>METHOD /route</c> with the endpoint's route pattern text, where
/// <c>ANY</c> stands for an endpoint that declares no method.
/// </para>
/// <para>Unknown fields are ignored. An entry with an empty list counts as not listed.</para>
/// </remarks>
[BsonIgnoreExtraElements]
[BsonNoId]
public sealed class ProjectFeatureGuards
{
    /// <summary>Prefix of the key; the service name follows it.</summary>
    public const string KeyPrefix = "project-feature-guards:";

    /// <summary>The operation that opens an endpoint to every member of the environment.</summary>
    public const string OpenOperation = "open";

    /// <summary>The service the document is for.</summary>
    [BsonElement("service")]
    [BsonIgnoreIfNull]
    public string? Service { get; init; }

    /// <summary>What can be granted, grouped by feature.</summary>
    [BsonElement("features")]
    [BsonIgnoreIfNull]
    public IReadOnlyList<ProjectFeature>? Features { get; init; }

    /// <summary>Endpoint key to the operations that open it.</summary>
    [BsonElement("endpoints")]
    [BsonIgnoreIfNull]
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Endpoints { get; init; }

    /// <summary>The key-value store key of a service's document: <c>project-feature-guards:{serviceName}</c>.</summary>
    public static string Key(string serviceName) => KeyPrefix + serviceName;
}

/// <summary>One grantable feature (for example a console menu) of <see cref="ProjectFeatureGuards"/>.</summary>
[BsonIgnoreExtraElements]
[BsonNoId]
public sealed class ProjectFeature
{
    [BsonElement("id")]
    public string Id { get; init; } = string.Empty;

    [BsonElement("label")]
    [BsonIgnoreIfNull]
    public string? Label { get; init; }

    [BsonElement("group")]
    [BsonIgnoreIfNull]
    public string? Group { get; init; }

    [BsonElement("order")]
    [BsonIgnoreIfNull]
    public int? Order { get; init; }

    [BsonElement("note")]
    [BsonIgnoreIfNull]
    public string? Note { get; init; }

    [BsonElement("rootOnly")]
    [BsonIgnoreIfNull]
    public bool? RootOnly { get; init; }

    /// <summary>The operations of the feature; granted as <c>{feature id}::{operation id}</c>.</summary>
    [BsonElement("operations")]
    [BsonIgnoreIfNull]
    public IReadOnlyList<ProjectFeatureOperation>? Operations { get; init; }
}

/// <summary>One grantable operation of a <see cref="ProjectFeature"/>.</summary>
[BsonIgnoreExtraElements]
[BsonNoId]
public sealed class ProjectFeatureOperation
{
    [BsonElement("id")]
    public string Id { get; init; } = string.Empty;

    [BsonElement("label")]
    [BsonIgnoreIfNull]
    public string? Label { get; init; }

    /// <summary>A warning to show before granting the operation.</summary>
    [BsonElement("warn")]
    [BsonIgnoreIfNull]
    public string? Warn { get; init; }
}
