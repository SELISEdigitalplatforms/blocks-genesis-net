namespace Blocks.Genesis;

public interface IBlocksSecret
{
    public string CacheConnectionString { get; set; }
    public string MessageConnectionString { get; set; }
    public string LogConnectionString { get; set; }
    public string MetricConnectionString { get; set; }
    public string TraceConnectionString { get; set; }
    public string LogDatabaseName { get; set; }
    public string MetricDatabaseName { get; set; }
    public string TraceDatabaseName { get; set; }
    public string ServiceName { get; set; }
    public string DatabaseConnectionString { get; set; }
    public string DevDatabaseConnectionString { get; set; }
    public string OtherDatabaseConnectionString { get; set; }
    public string RootDatabaseName { get; set; }
    public bool EnableHsts { get; set; }
    public string SshHost { get; set; }
    public string SshUsername { get; set; }
    public string SshPassword { get; set; }
    public string SshNginxTemplate { get; set; }
    public string ProdDatabaseConnectionString { get; set; }
    public string LmtMessageConnectionString { get; set; }
    public string LmtBlobStorageConnectionString { get; set; }
    public string ProdVaultUrl { get; set; }
    public string AllowedCorsOrigins { get; set; }

    /// <summary>
    /// Requests per second allowed per authenticated subject on protected endpoints.
    /// 0 means unset. The <c>UserRateLimitPerSecond</c> environment variable takes priority.
    /// </summary>
    public int UserRateLimitPerSecond { get; set; }

    /// <summary>
    /// Key ring for <see cref="Tenant.DbConnectionString"/> encryption: <c>&lt;version&gt;:&lt;base64 32-byte key&gt;</c>
    /// entries joined by <c>;</c>, first entry = current key. Empty means no key: plain values only.
    /// See <see cref="TenantDbConnectionProtector"/>. Default member so other implementations keep compiling.
    /// </summary>
    public string TenantDbEncryptionKeys => string.Empty;
}
