using System.Security.Cryptography;
using System.Text;

namespace Blocks.Genesis;

/// <summary>
/// AES-256-GCM protection of <see cref="Tenant.DbConnectionString"/>.
/// <para>
/// Key ring (secret <c>TenantDbEncryptionKeys</c>, loaded like every other BlocksSecret value):
/// <c>&lt;version&gt;:&lt;base64 32-byte key&gt;</c> entries joined by <c>;</c>. The first entry is the
/// current key and is used to encrypt; every entry can decrypt, so an old key stays listed
/// after a rotation until all values are re-encrypted. Version: 1-32 chars of A-Z, a-z, 0-9, '-', '_'.
/// </para>
/// <para>
/// Value: <c>enc:v1:&lt;version&gt;:&lt;base64(nonce12|cipher|tag16)&gt;</c>, AAD
/// <c>tenant-db:&lt;TenantId&gt;</c>, so a value copied to another tenant does not decrypt.
/// The migration script in the Blocks migration bundle writes the same bytes.
/// </para>
/// </summary>
public sealed class TenantDbConnectionProtector : ITenantDbConnectionProtector
{
    public const string EncryptedPrefix = "enc:";
    public const string FormatPrefix = "enc:v1:";

    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int MaxVersionLength = 32;
    private const string AadPrefix = "tenant-db:";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly Dictionary<string, byte[]> _keys;
    private readonly string? _currentVersion;

    /// <param name="keyRing">The key ring text; null or blank means no key (plain values only).</param>
    /// <exception cref="InvalidOperationException">The key ring is malformed. The message holds no key.</exception>
    public TenantDbConnectionProtector(string? keyRing)
    {
        _keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(keyRing))
        {
            return;
        }

        var entries = keyRing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = 0; index < entries.Length; index++)
        {
            var (version, key) = ParseKeyEntry(entries[index], index);
            if (!_keys.TryAdd(version, key))
            {
                throw new InvalidOperationException($"Tenant DB key ring: key version '{version}' is listed twice.");
            }

            _currentVersion ??= version;
        }
    }

    /// <summary>Builds the protector from the <c>TenantDbEncryptionKeys</c> secret.</summary>
    public static TenantDbConnectionProtector FromBlocksSecret(IBlocksSecret? blocksSecret)
        => new(blocksSecret?.TenantDbEncryptionKeys);

    public bool CanEncrypt => _currentVersion is not null;

    /// <summary>True when the stored value is encrypted (or claims to be), false for a plain string.</summary>
    public static bool IsEncrypted(string? storedConnectionString)
        => storedConnectionString is not null && storedConnectionString.StartsWith(EncryptedPrefix, StringComparison.Ordinal);

    public string Encrypt(string tenantId, string plainConnectionString)
    {
        EnsureTenantId(tenantId);
        ArgumentNullException.ThrowIfNull(plainConnectionString);

        return EncryptWithNonce(tenantId, plainConnectionString, RandomNumberGenerator.GetBytes(NonceSize));
    }

    // Fixed nonce only for the cross-language test vectors; production uses a random nonce.
    internal string EncryptWithNonce(string tenantId, string plainConnectionString, byte[] nonce)
    {
        if (_currentVersion is null)
        {
            throw new TenantDbConnectionProtectionException(tenantId, "no encryption key is configured (TenantDbEncryptionKeys).");
        }

        if (IsEncrypted(plainConnectionString))
        {
            throw new TenantDbConnectionProtectionException(tenantId, "the value is already encrypted.");
        }

        var plain = StrictUtf8.GetBytes(plainConnectionString);
        var payload = new byte[NonceSize + plain.Length + TagSize];
        nonce.AsSpan(0, NonceSize).CopyTo(payload);

        using (var aes = new AesGcm(_keys[_currentVersion], TagSize))
        {
            aes.Encrypt(
                nonce.AsSpan(0, NonceSize),
                plain,
                payload.AsSpan(NonceSize, plain.Length),
                payload.AsSpan(NonceSize + plain.Length, TagSize),
                Aad(tenantId));
        }

        return $"{FormatPrefix}{_currentVersion}:{Convert.ToBase64String(payload)}";
    }

    public string Decrypt(string tenantId, string storedConnectionString)
    {
        EnsureTenantId(tenantId);
        if (!IsEncrypted(storedConnectionString))
        {
            // Plain value: records written before the migration keep working.
            return storedConnectionString;
        }

        var (version, payload) = ParseStoredValue(tenantId, storedConnectionString);
        if (!_keys.TryGetValue(version, out var key))
        {
            throw new TenantDbConnectionProtectionException(tenantId, $"key version '{version}' is not in the key ring.");
        }

        var cipherLength = payload.Length - NonceSize - TagSize;
        var plain = new byte[cipherLength];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(
                payload.AsSpan(0, NonceSize),
                payload.AsSpan(NonceSize, cipherLength),
                payload.AsSpan(NonceSize + cipherLength, TagSize),
                plain,
                Aad(tenantId));
            return StrictUtf8.GetString(plain);
        }
        catch (CryptographicException ex)
        {
            throw new TenantDbConnectionProtectionException(tenantId, "decryption failed (wrong key, changed value, or value of another tenant).", ex);
        }
        catch (ArgumentException ex)
        {
            // Invalid UTF-8 after a successful decrypt; the inner message holds no bytes.
            throw new TenantDbConnectionProtectionException(tenantId, "decrypted value is not valid text.", ex);
        }
    }

    private static (string Version, byte[] Payload) ParseStoredValue(string tenantId, string stored)
    {
        if (!stored.StartsWith(FormatPrefix, StringComparison.Ordinal))
        {
            throw new TenantDbConnectionProtectionException(tenantId, "unsupported encryption format.");
        }

        var rest = stored.AsSpan(FormatPrefix.Length);
        var separator = rest.IndexOf(':');
        if (separator <= 0)
        {
            throw new TenantDbConnectionProtectionException(tenantId, "malformed encrypted value.");
        }

        var version = rest[..separator].ToString();
        if (!IsValidVersion(version))
        {
            throw new TenantDbConnectionProtectionException(tenantId, "malformed key version.");
        }

        var payload = new byte[rest.Length];
        if (!Convert.TryFromBase64Chars(rest[(separator + 1)..], payload, out var written) || written <= NonceSize + TagSize)
        {
            throw new TenantDbConnectionProtectionException(tenantId, "malformed encrypted value.");
        }

        return (version, payload[..written]);
    }

    private static (string Version, byte[] Key) ParseKeyEntry(string entry, int index)
    {
        var separator = entry.IndexOf(':');
        var version = separator > 0 ? entry[..separator] : string.Empty;
        if (!IsValidVersion(version))
        {
            throw new InvalidOperationException($"Tenant DB key ring: entry {index + 1} has no valid '<version>:<base64 key>' form.");
        }

        var key = new byte[KeySize + 3];
        if (!Convert.TryFromBase64String(entry[(separator + 1)..], key, out var written) || written != KeySize)
        {
            throw new InvalidOperationException($"Tenant DB key ring: key version '{version}' is not a base64 32-byte key.");
        }

        return (version, key[..KeySize]);
    }

    private static bool IsValidVersion(string version)
    {
        return version.Length is > 0 and <= MaxVersionLength
            && version.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');
    }

    private static void EnsureTenantId(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant id is required.", nameof(tenantId));
        }
    }

    private static byte[] Aad(string tenantId) => StrictUtf8.GetBytes(AadPrefix + tenantId);
}
