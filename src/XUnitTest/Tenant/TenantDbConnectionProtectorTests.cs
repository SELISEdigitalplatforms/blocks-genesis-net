using Blocks.Genesis;
using System.Security.Cryptography;

namespace XUnitTest.Tenant;

public class TenantDbConnectionProtectorTests
{
    // Fake values for tests only. The same vector is in the migration script's tests
    // (blocks-spec/output/mongo-string-encryption/test/vectors.mjs): C# and JS must write and
    // read the same bytes.
    internal const string VectorKeyRing = "t1:AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    internal const string VectorTenantId = "TENANT-A";
    internal const string VectorPlain = "mongodb://fake-user:fake-pass@db.example.test:27017/?authSource=admin";
    internal const string VectorEncrypted = "enc:v1:t1:oKGio6Slpqeoqaqri3cSSiqvYIVNSuGybB/tqwPJKyr01ikJsX5H9QzrEWP8Ez+ewlI/WHHoYbt9QLHOdypxZ12xbwopDWQr1hPgjdXY6AZeiuSj5+Ub6AgTZemDXATJvQ==";
    private static readonly byte[] VectorNonce = [0xa0, 0xa1, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xab];

    private const string TenantA = "TENANT-A";
    private const string TenantB = "TENANT-B";

    internal static string NewKeyRing(string version) => $"{version}:{Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))}";

    [Fact]
    public void EncryptedValue_DecryptsToOriginal_AndUsesFreshNonceEachTime()
    {
        var protector = new TenantDbConnectionProtector(NewKeyRing("k1"));

        var first = protector.Encrypt(TenantA, VectorPlain);
        var second = protector.Encrypt(TenantA, VectorPlain);

        Assert.StartsWith("enc:v1:k1:", first);
        Assert.NotEqual(first, second);
        Assert.True(TenantDbConnectionProtector.IsEncrypted(first));
        Assert.Equal(VectorPlain, protector.Decrypt(TenantA, first));
    }

    [Fact]
    public void CSharpCiphertext_MatchesSharedVector_ForMigrationScript()
    {
        var protector = new TenantDbConnectionProtector(VectorKeyRing);

        Assert.Equal(VectorEncrypted, protector.EncryptWithNonce(VectorTenantId, VectorPlain, VectorNonce));
    }

    [Fact]
    public void SharedVector_WrittenByMigrationScript_DecryptsInCSharp()
    {
        var protector = new TenantDbConnectionProtector(VectorKeyRing);

        Assert.Equal(VectorPlain, protector.Decrypt(VectorTenantId, VectorEncrypted));
    }

    [Fact]
    public void ValueCopiedToAnotherTenant_DoesNotDecrypt()
    {
        var protector = new TenantDbConnectionProtector(NewKeyRing("k1"));
        var encrypted = protector.Encrypt(TenantA, VectorPlain);

        AssertFailsWithoutLeak(() => protector.Decrypt(TenantB, encrypted), TenantB, encrypted);
    }

    [Fact]
    public void ChangedCiphertext_DoesNotDecrypt()
    {
        var protector = new TenantDbConnectionProtector(NewKeyRing("k1"));
        var encrypted = protector.Encrypt(TenantA, VectorPlain);
        var prefixLength = "enc:v1:k1:".Length;
        var payload = Convert.FromBase64String(encrypted[prefixLength..]);
        payload[20] ^= 0x01;
        var tampered = encrypted[..prefixLength] + Convert.ToBase64String(payload);

        AssertFailsWithoutLeak(() => protector.Decrypt(TenantA, tampered), TenantA, tampered);
    }

    [Fact]
    public void WrongKeyWithSameVersion_DoesNotDecrypt()
    {
        var encrypted = new TenantDbConnectionProtector(NewKeyRing("k1")).Encrypt(TenantA, VectorPlain);
        var otherKey = new TenantDbConnectionProtector(NewKeyRing("k1"));

        AssertFailsWithoutLeak(() => otherKey.Decrypt(TenantA, encrypted), TenantA, encrypted);
    }

    [Fact]
    public void UnknownKeyVersion_DoesNotDecrypt()
    {
        var encrypted = new TenantDbConnectionProtector(NewKeyRing("k9")).Encrypt(TenantA, VectorPlain);
        var protector = new TenantDbConnectionProtector(NewKeyRing("k1"));

        var ex = AssertFailsWithoutLeak(() => protector.Decrypt(TenantA, encrypted), TenantA, encrypted);
        Assert.Contains("'k9'", ex.Message);
    }

    [Theory]
    [InlineData("enc:v1:k1:not base64!")]
    [InlineData("enc:v1:k1:AAAA")]
    [InlineData("enc:v1::AAAA")]
    [InlineData("enc:v2:k1:AAAA")]
    public void MalformedEncryptedValue_FailsAndIsNeverUsedAsPlain(string stored)
    {
        var protector = new TenantDbConnectionProtector(NewKeyRing("k1"));

        AssertFailsWithoutLeak(() => protector.Decrypt(TenantA, stored), TenantA, stored);
    }

    [Fact]
    public void PlainValue_PassesThroughUnchanged_WithOrWithoutKeys()
    {
        Assert.Equal(VectorPlain, new TenantDbConnectionProtector(NewKeyRing("k1")).Decrypt(TenantA, VectorPlain));
        Assert.Equal(VectorPlain, new TenantDbConnectionProtector(null).Decrypt(TenantA, VectorPlain));
        Assert.False(TenantDbConnectionProtector.IsEncrypted(VectorPlain));
    }

    [Fact]
    public void AfterRotation_NewValuesUseFirstKey_AndOldValuesStillDecrypt()
    {
        var oldRing = NewKeyRing("k1");
        var oldValue = new TenantDbConnectionProtector(oldRing).Encrypt(TenantA, VectorPlain);
        var rotated = new TenantDbConnectionProtector($"{NewKeyRing("k2")}; {oldRing}");

        var newValue = rotated.Encrypt(TenantA, VectorPlain);

        Assert.StartsWith("enc:v1:k2:", newValue);
        Assert.Equal(VectorPlain, rotated.Decrypt(TenantA, oldValue));
        Assert.Equal(VectorPlain, rotated.Decrypt(TenantA, newValue));
    }

    [Fact]
    public void Encrypt_WithoutKey_FailsClearly()
    {
        var protector = new TenantDbConnectionProtector("  ");

        Assert.False(protector.CanEncrypt);
        AssertFailsWithoutLeak(() => protector.Encrypt(TenantA, VectorPlain), TenantA, VectorPlain);
    }

    [Fact]
    public void Encrypt_AlreadyEncryptedValue_IsRefused()
    {
        var protector = new TenantDbConnectionProtector(NewKeyRing("k1"));
        var encrypted = protector.Encrypt(TenantA, VectorPlain);

        AssertFailsWithoutLeak(() => protector.Encrypt(TenantA, encrypted), TenantA, encrypted);
    }

    [Theory]
    [InlineData("k1")]
    [InlineData("k1:c2hvcnQ=")]
    [InlineData("bad version:AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=")]
    [InlineData("k1:AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=;k1:AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=")]
    public void MalformedKeyRing_IsRejected_WithoutShowingKeys(string keyRing)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new TenantDbConnectionProtector(keyRing));

        Assert.DoesNotContain("AAECAwQF", ex.Message);
        Assert.DoesNotContain("c2hvcnQ", ex.Message);
    }

    [Fact]
    public void FromBlocksSecret_ReadsTheKeyRingSecret()
    {
        var secret = new BlocksSecret { TenantDbEncryptionKeys = VectorKeyRing };

        var protector = TenantDbConnectionProtector.FromBlocksSecret(secret);

        Assert.Equal(VectorPlain, protector.Decrypt(VectorTenantId, VectorEncrypted));
    }

    private static TenantDbConnectionProtectionException AssertFailsWithoutLeak(Func<string> action, string tenantId, string secretValue)
    {
        var ex = Assert.Throws<TenantDbConnectionProtectionException>(action);

        Assert.Equal(tenantId, ex.TenantId);
        Assert.Contains(tenantId, ex.Message);
        var everything = ex.ToString();
        Assert.DoesNotContain(secretValue, everything);
        Assert.DoesNotContain(VectorPlain, everything);
        Assert.DoesNotContain("fake-pass", everything);
        return ex;
    }
}
