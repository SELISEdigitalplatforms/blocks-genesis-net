using Blocks.Genesis;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Moq;
using StackExchange.Redis;
using System.Text.Json;
using XUnitTest.TestDoubles;

namespace XUnitTest.Tenant;

/// <summary>
/// The tenant cache decrypts the stored Mongo string once and holds only the plain copy;
/// a value that cannot be decrypted is never served and never logged.
/// </summary>
public class TenantsConnectionEncryptionTests
{
    private const string MongoConnectionString = "mongodb://127.0.0.1:27017";
    private const string TenantMongo = "mongodb://fake-user:fake-pass@db.example.test:27017/?authSource=admin";
    private const string UpdatesChannel = "tenant::updates";
    private const string UpsertAction = "upsert";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DatabaseRead_OfEncryptedValue_CachesAndServesPlainString()
    {
        var databaseName = $"tenants-enc-{Guid.NewGuid():N}";
        var client = new MongoClient(MongoConnectionString);
        try
        {
            var protector = new TenantDbConnectionProtector(TenantDbConnectionProtectorTests.NewKeyRing("k1"));
            var stored = MakeTenant("tenant-enc", protector.Encrypt("tenant-enc", TenantMongo));
            await client.GetDatabase(databaseName).GetCollection<Blocks.Genesis.Tenant>("Tenants").InsertOneAsync(stored);
            using var tenants = CreateTenants(databaseName, protector, out _, out _);

            var (_, connection) = tenants.GetTenantDatabaseConnectionString("tenant-enc");

            Assert.Equal(TenantMongo, connection);
            Assert.Equal(TenantMongo, TenantCacheView.Of(tenants)["tenant-enc"].DbConnectionString);
            Assert.Equal(TenantMongo, tenants.GetTenantDatabaseConnectionStrings()["tenant-enc"].Item2);
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DatabaseRead_WithWrongKey_ServesNothing_AndLogsTenantIdOnly()
    {
        var databaseName = $"tenants-enc-{Guid.NewGuid():N}";
        var client = new MongoClient(MongoConnectionString);
        try
        {
            var writer = new TenantDbConnectionProtector(TenantDbConnectionProtectorTests.NewKeyRing("k1"));
            var encrypted = writer.Encrypt("tenant-wrong", TenantMongo);
            await client.GetDatabase(databaseName).GetCollection<Blocks.Genesis.Tenant>("Tenants")
                .InsertOneAsync(MakeTenant("tenant-wrong", encrypted));
            var reader = new TenantDbConnectionProtector(TenantDbConnectionProtectorTests.NewKeyRing("k1"));
            using var tenants = CreateTenants(databaseName, reader, out _, out var logger);

            Assert.Null(tenants.GetTenantByID("tenant-wrong"));
            Assert.Equal((null, null), tenants.GetTenantDatabaseConnectionString("tenant-wrong"));

            Assert.Empty(TenantCacheView.Of(tenants));
            AssertLoggedTenantIdButNoValue(logger, "tenant-wrong", encrypted);
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName);
        }
    }

    [Fact]
    public void UpdateEvent_WithEncryptedValue_CachesPlainString()
    {
        var protector = new TenantDbConnectionProtector(TenantDbConnectionProtectorTests.NewKeyRing("k1"));
        using var tenants = CreateTenants($"tenants-enc-{Guid.NewGuid():N}", protector, out var handler, out _);

        handler(RedisChannel.Literal(UpdatesChannel), JsonSerializer.Serialize(new TenantCacheUpdateMessage
        {
            Action = UpsertAction,
            Tenant = MakeTenant("tenant-upd", protector.Encrypt("tenant-upd", TenantMongo))
        }));

        Assert.Equal(TenantMongo, TenantCacheView.Of(tenants)["tenant-upd"].DbConnectionString);
    }

    [Fact]
    public void UpdateEvent_WithValueOfAnotherTenant_KeepsCachedCopy_AndLogsTenantIdOnly()
    {
        var protector = new TenantDbConnectionProtector(TenantDbConnectionProtectorTests.NewKeyRing("k1"));
        using var tenants = CreateTenants($"tenants-enc-{Guid.NewGuid():N}", protector, out var handler, out var logger);
        TenantCacheView.Of(tenants)["tenant-a"] = MakeTenant("tenant-a", TenantMongo);
        var copiedFromOtherTenant = protector.Encrypt("tenant-b", "mongodb://other.example.test:27017");

        handler(RedisChannel.Literal(UpdatesChannel), JsonSerializer.Serialize(new TenantCacheUpdateMessage
        {
            Action = UpsertAction,
            Tenant = MakeTenant("tenant-a", copiedFromOtherTenant)
        }));

        Assert.Equal(TenantMongo, TenantCacheView.Of(tenants)["tenant-a"].DbConnectionString);
        AssertLoggedTenantIdButNoValue(logger, "tenant-a", copiedFromOtherTenant);
        Assert.DoesNotContain("other.example.test", logger.AllText());
    }

    [Fact]
    public void UpdateEvent_WithPlainValue_KeepsWorkingBeforeMigration()
    {
        using var tenants = CreateTenants($"tenants-enc-{Guid.NewGuid():N}", new TenantDbConnectionProtector(null), out var handler, out _);

        handler(RedisChannel.Literal(UpdatesChannel), JsonSerializer.Serialize(new TenantCacheUpdateMessage
        {
            Action = UpsertAction,
            Tenant = MakeTenant("tenant-plain", TenantMongo)
        }));

        Assert.Equal(TenantMongo, TenantCacheView.Of(tenants)["tenant-plain"].DbConnectionString);
    }

    [Fact]
    public void PublicConstructor_TakesKeyRingFromBlocksSecret()
    {
        var keyRing = TenantDbConnectionProtectorTests.NewKeyRing("k1");
        var protector = new TenantDbConnectionProtector(keyRing);
        var cacheClient = NewCacheClient(out var captured);
        var secret = new Mock<IBlocksSecret>();
        secret.SetupGet(s => s.DatabaseConnectionString).Returns(MongoConnectionString);
        secret.SetupGet(s => s.RootDatabaseName).Returns($"tenants-enc-{Guid.NewGuid():N}");
        secret.SetupGet(s => s.TenantDbEncryptionKeys).Returns(keyRing);
        using var tenants = new Tenants(new Mock<ILogger<Tenants>>().Object, secret.Object, cacheClient.Object);

        captured()(RedisChannel.Literal(UpdatesChannel), JsonSerializer.Serialize(new TenantCacheUpdateMessage
        {
            Action = UpsertAction,
            Tenant = MakeTenant("tenant-secret", protector.Encrypt("tenant-secret", TenantMongo))
        }));

        Assert.Equal(TenantMongo, TenantCacheView.Of(tenants)["tenant-secret"].DbConnectionString);
    }

    private static void AssertLoggedTenantIdButNoValue(RecordingLogger<Tenants> logger, string tenantId, string storedValue)
    {
        var errors = logger.At(LogLevel.Error);
        Assert.NotEmpty(errors);
        Assert.All(errors, error => Assert.Contains(tenantId, error.Message));
        var everything = logger.AllText() + string.Join("\n", logger.Entries.Select(e => e.Exception?.ToString()));
        Assert.DoesNotContain(storedValue, everything);
        Assert.DoesNotContain(TenantMongo, everything);
        Assert.DoesNotContain("fake-pass", everything);
    }

    private static Tenants CreateTenants(
        string databaseName,
        ITenantDbConnectionProtector protector,
        out Action<RedisChannel, RedisValue> handler,
        out RecordingLogger<Tenants> logger)
    {
        var cacheClient = NewCacheClient(out var captured);
        var secret = new Mock<IBlocksSecret>();
        secret.SetupGet(s => s.DatabaseConnectionString).Returns(MongoConnectionString);
        secret.SetupGet(s => s.RootDatabaseName).Returns(databaseName);
        logger = new RecordingLogger<Tenants>();

        var tenants = new Tenants(logger, secret.Object, cacheClient.Object, TimeProvider.System, _ => null, protector);
        handler = captured();
        return tenants;
    }

    private static Mock<ICacheClient> NewCacheClient(out Func<Action<RedisChannel, RedisValue>> captured)
    {
        Action<RedisChannel, RedisValue>? handler = null;
        var cacheClient = new Mock<ICacheClient>();
        cacheClient.Setup(c => c.SubscribeAsync(It.IsAny<string>(), It.IsAny<Action<RedisChannel, RedisValue>>()))
                   .Callback<string, Action<RedisChannel, RedisValue>>((_, h) => handler = h)
                   .Returns(Task.CompletedTask);
        cacheClient.Setup(c => c.UnsubscribeAsync(It.IsAny<string>())).Returns(Task.CompletedTask);
        captured = () => handler ?? throw new InvalidOperationException("Tenants did not subscribe to updates.");
        return cacheClient;
    }

    private static Blocks.Genesis.Tenant MakeTenant(string tenantId, string dbConnectionString)
    {
        return new Blocks.Genesis.Tenant
        {
            TenantId = tenantId,
            DbConnectionString = dbConnectionString,
            JwtTokenParameters = new JwtTokenParameters
            {
                Issuer = "issuer", Subject = "subject", Audiences = [],
                PublicCertificatePath = "path", PublicCertificatePassword = string.Empty,
                PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow
            }
        };
    }
}
