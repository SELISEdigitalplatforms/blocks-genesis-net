namespace Blocks.Genesis;

/// <summary>
/// Encrypts and decrypts <see cref="Tenant.DbConnectionString"/> as stored in the tenant record.
/// Stored format: <c>enc:v1:&lt;keyVersion&gt;:&lt;base64(nonce12|cipher|tag16)&gt;</c>, AES-256-GCM,
/// bound to the tenant id. A value without the <c>enc:</c> prefix is a plain string and passes
/// through unchanged.
/// </summary>
public interface ITenantDbConnectionProtector
{
    /// <summary>True when a current key is configured, so <see cref="Encrypt"/> can be used.</summary>
    bool CanEncrypt { get; }

    /// <summary>Encrypts a plain connection string for the tenant with the current key.</summary>
    /// <exception cref="TenantDbConnectionProtectionException">No key is configured.</exception>
    string Encrypt(string tenantId, string plainConnectionString);

    /// <summary>
    /// Returns the plain connection string. A plain stored value is returned unchanged.
    /// </summary>
    /// <exception cref="TenantDbConnectionProtectionException">
    /// The value is encrypted but its key version is unknown, it was changed, it belongs to
    /// another tenant, or it is malformed. The message names the tenant, never the value.
    /// </exception>
    string Decrypt(string tenantId, string storedConnectionString);
}
