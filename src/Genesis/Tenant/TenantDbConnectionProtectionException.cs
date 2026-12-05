namespace Blocks.Genesis;

/// <summary>
/// A tenant's database connection string could not be encrypted or decrypted. The message
/// names the tenant and the reason, never the connection string or a key.
/// </summary>
public sealed class TenantDbConnectionProtectionException : Exception
{
    public TenantDbConnectionProtectionException(string tenantId, string reason)
        : base($"Database connection string of tenant '{tenantId}' cannot be used: {reason}")
    {
        TenantId = tenantId;
    }

    public TenantDbConnectionProtectionException(string tenantId, string reason, Exception innerException)
        : base($"Database connection string of tenant '{tenantId}' cannot be used: {reason}", innerException)
    {
        TenantId = tenantId;
    }

    public string TenantId { get; }
}
