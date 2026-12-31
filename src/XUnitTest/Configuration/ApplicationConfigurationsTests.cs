using Blocks.Genesis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;
using StackExchange.Redis;
using System.Reflection;

namespace XUnitTest.Configuration;

[Collection("DirectorySensitiveTests")]
public class ApplicationConfigurationsTests
{
    [Fact]
    public async Task ConfigureLogAndSecretsAsync_ShouldSetServiceName_ForOnPremVault()
    {
        var previousServiceName = Environment.GetEnvironmentVariable("BlocksSecret__ServiceName");
        var previousLog = Environment.GetEnvironmentVariable("BlocksSecret__LogConnectionString");
        var previousMetric = Environment.GetEnvironmentVariable("BlocksSecret__MetricConnectionString");
        var previousTrace = Environment.GetEnvironmentVariable("BlocksSecret__TraceConnectionString");
        var previousEnableHsts = Environment.GetEnvironmentVariable("BlocksSecret__EnableHsts");

        try
        {
            Environment.SetEnvironmentVariable("BlocksSecret__ServiceName", "env-will-be-overwritten");
            Environment.SetEnvironmentVariable("BlocksSecret__LogConnectionString", string.Empty);
            Environment.SetEnvironmentVariable("BlocksSecret__MetricConnectionString", string.Empty);
            Environment.SetEnvironmentVariable("BlocksSecret__TraceConnectionString", string.Empty);
            Environment.SetEnvironmentVariable("BlocksSecret__EnableHsts", "true");

            var secret = await ApplicationConfigurations.ConfigureLogAndSecretsAsync("svc-config", VaultType.OnPrem);

            Assert.NotNull(secret);
            Assert.Equal("svc-config", secret.ServiceName);
            Assert.True(secret.EnableHsts);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BlocksSecret__ServiceName", previousServiceName);
            Environment.SetEnvironmentVariable("BlocksSecret__LogConnectionString", previousLog);
            Environment.SetEnvironmentVariable("BlocksSecret__MetricConnectionString", previousMetric);
            Environment.SetEnvironmentVariable("BlocksSecret__TraceConnectionString", previousTrace);
            Environment.SetEnvironmentVariable("BlocksSecret__EnableHsts", previousEnableHsts);
        }
    }

    [Fact]
    public void ConfigureKestrel_ShouldConfigureBuilderPortsWithoutThrowing()
    {
        var previousHttp1 = Environment.GetEnvironmentVariable("HTTP1_PORT");
        var previousHttp2 = Environment.GetEnvironmentVariable("HTTP2_PORT");

        try
        {
            Environment.SetEnvironmentVariable("HTTP1_PORT", "5100");
            Environment.SetEnvironmentVariable("HTTP2_PORT", "5101");

            var builder = WebApplication.CreateBuilder();
            var ex = Record.Exception(() => ApplicationConfigurations.ConfigureKestrel(builder));

            Assert.Null(ex);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HTTP1_PORT", previousHttp1);
            Environment.SetEnvironmentVariable("HTTP2_PORT", previousHttp2);
        }
    }

    [Fact]
    public void ConfigureApi_AndConfigureMiddleware_ShouldExecutePipeline()
    {
        SetPrivateStaticField("_blocksSecret", new BlocksSecret { EnableHsts = false });
        SetPrivateStaticField("_blocksSwaggerOptions", null);
        SetPrivateStaticField("_serviceName", "svc-pipeline");

        var builder = WebApplication.CreateBuilder();
        RegisterApiPrerequisites(builder.Services);
        ApplicationConfigurations.ConfigureApi(builder.Services, "svc-pipeline");
        var app = builder.Build();

        var ex = Record.Exception(() => ApplicationConfigurations.ConfigureMiddleware(app));
        Assert.Null(ex);
    }

    [Fact]
    public void ConfigureMicroserviceMiddleware_ShouldInvokeAllOptionalHooks_WhenProvided()
    {
        SetPrivateStaticField("_blocksSecret", new BlocksSecret { EnableHsts = true });
        SetPrivateStaticField("_blocksSwaggerOptions", new BlocksSwaggerOptions
        {
            ServiceName = "svc",
            Version = "v1",
            XmlCommentsFilePath = "swagger-enabled.xml",
            EnableBearerAuth = false
        });
        SetPrivateStaticField("_serviceName", "svc-hooks");

        var builder = WebApplication.CreateBuilder();
        RegisterApiPrerequisites(builder.Services);
        builder.Services.AddBlocksSwagger(new BlocksSwaggerOptions
        {
            ServiceName = "svc",
            Version = "v1",
            XmlCommentsFilePath = "swagger-enabled.xml",
            EnableBearerAuth = false
        });
        ApplicationConfigurations.ConfigureApi(builder.Services, "svc-hooks");
        var app = builder.Build();

        var beforeAuthCalled = false;
        var afterAuthorizationCalled = false;
        var beforeControllerMappingCalled = false;
        var afterControllerMappingCalled = false;

        ApplicationConfigurations.ConfigureMicroserviceMiddleware(
            app,
            beforeAuthentication: _ => beforeAuthCalled = true,
            afterAuthorization: _ => afterAuthorizationCalled = true,
            beforeControllerMapping: _ => beforeControllerMappingCalled = true,
            afterControllerMapping: _ => afterControllerMappingCalled = true);

        Assert.True(beforeAuthCalled);
        Assert.True(afterAuthorizationCalled);
        Assert.True(beforeControllerMappingCalled);
        Assert.True(afterControllerMappingCalled);
    }

#pragma warning disable CA1707, CA2007 // same naming and await style as the tests around it
    // C18 of blocks-genesis-net#255: the shared CORS policy lets an allowed origin send the three verification headers.
    [Fact]
    public async Task ConfigureMicroserviceMiddleware_CorsPreflight_AllowsApiVerificationHeaders()
    {
        SetPrivateStaticField("_blocksSecret", new BlocksSecret { EnableHsts = false, AllowedCorsOrigins = "https://allowed.example.com" });
        SetPrivateStaticField("_blocksSwaggerOptions", null);
        SetPrivateStaticField("_serviceName", "svc-cors");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        RegisterApiPrerequisites(builder.Services);
        builder.Services.AddSingleton(Mock.Of<IBlocksSecret>(s => s.DatabaseConnectionString == "mongodb://127.0.0.1:27017" && s.RootDatabaseName == "cors-test"));
        builder.Services.AddSingleton(Mock.Of<ICryptoService>());
        builder.Services.AddSingleton(Mock.Of<IDbContextProvider>());
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        builder.Services.AddAntiforgery();
        builder.Services.AddControllers();
        await using var app = builder.Build();
        ApplicationConfigurations.ConfigureMicroserviceMiddleware(app);
        await app.StartAsync();
        using var client = app.GetTestClient();

        var requested = string.Join(",", ApiVerificationConstants.CaptchaTokenHeader, ApiVerificationConstants.MfaIdHeader, ApiVerificationConstants.MfaCodeHeader);
        using var allowed = new HttpRequestMessage(HttpMethod.Options, "/api/os/example");
        allowed.Headers.Add("Origin", "https://allowed.example.com");
        allowed.Headers.Add("Access-Control-Request-Method", "POST");
        allowed.Headers.Add("Access-Control-Request-Headers", requested);
        var response = await client.SendAsync(allowed);

        Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("https://allowed.example.com", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var allowedHeaders = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers"));
        foreach (var header in requested.Split(','))
        {
            Assert.Contains(header, allowedHeaders, StringComparison.OrdinalIgnoreCase);
        }

        using var other = new HttpRequestMessage(HttpMethod.Options, "/api/os/example");
        other.Headers.Add("Origin", "https://other.example.com");
        other.Headers.Add("Access-Control-Request-Method", "POST");
        other.Headers.Add("Access-Control-Request-Headers", requested);
        var refused = await client.SendAsync(other);
        Assert.False(refused.Headers.Contains("Access-Control-Allow-Origin"));

        await app.StopAsync();
    }

#pragma warning restore CA1707, CA2007

    [Fact]
    public void GetAppSettingsFileName_ShouldReturnDefault_WhenEnvironmentIsMissing()
    {
        var previousEnvironment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");

        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", null);

            var fileName = InvokeGetAppSettingsFileName();

            Assert.Equal("appsettings.json", fileName);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", previousEnvironment);
        }
    }

    [Fact]
    public void GetAppSettingsFileName_ShouldReturnEnvironmentSpecificFile_WhenEnvironmentIsSet()
    {
        var previousEnvironment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");

        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");

            var fileName = InvokeGetAppSettingsFileName();

            Assert.Equal("appsettings.Development.json", fileName);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", previousEnvironment);
        }
    }

    [Fact]
    public void ConfigureApiEnv_ShouldLoadEnvironmentSpecificSettings_AndInitializeLmtProvider()
    {
        var previousDirectory = Directory.GetCurrentDirectory();
        var previousEnvironment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        var previousMaxRetries = Environment.GetEnvironmentVariable("MaxRetries");
        var previousMaxFailedBatches = Environment.GetEnvironmentVariable("MaxFailedBatches");

        var tempDirectory = CreateTempDirectory();

        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
            Environment.SetEnvironmentVariable("MaxRetries", "99");
            Environment.SetEnvironmentVariable("MaxFailedBatches", "199");

            File.WriteAllText(Path.Combine(tempDirectory, "appsettings.json"), "{}");
            File.WriteAllText(Path.Combine(tempDirectory, "appsettings.Development.json"),
                """
                {
                  "Lmt": {
                    "MaxRetries": "7",
                    "MaxFailedBatches": "17"
                  },
                  "SwaggerOptions": {
                    "Title": "Test API",
                    "Version": "v-test"
                  }
                }
                """);

            Directory.SetCurrentDirectory(tempDirectory);

            var builder = new HostApplicationBuilder();

            ApplicationConfigurations.ConfigureApiEnv(builder, Array.Empty<string>());

            Assert.Equal(7, InvokeLmtConfigurationProviderIntMethod("GetMaxRetries"));
            Assert.Equal(17, InvokeLmtConfigurationProviderIntMethod("GetMaxFailedBatches"));

            var swaggerOptions = GetPrivateStaticFieldValue<BlocksSwaggerOptions>("_blocksSwaggerOptions");
            Assert.NotNull(swaggerOptions);
            Assert.Equal("Test API", swaggerOptions.Title);
            Assert.Equal("v-test", swaggerOptions.Version);
        }
        finally
        {
            RestoreCurrentDirectory(previousDirectory);
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", previousEnvironment);
            Environment.SetEnvironmentVariable("MaxRetries", previousMaxRetries);
            Environment.SetEnvironmentVariable("MaxFailedBatches", previousMaxFailedBatches);
            TryDeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public void ConfigureWorkerEnv_ShouldLoadEnvironmentSpecificSettings_AndInitializeLmtProvider()
    {
        var previousDirectory = Directory.GetCurrentDirectory();
        var previousEnvironment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        var previousMaxRetries = Environment.GetEnvironmentVariable("MaxRetries");
        var previousMaxFailedBatches = Environment.GetEnvironmentVariable("MaxFailedBatches");

        var tempDirectory = CreateTempDirectory();

        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Staging");
            Environment.SetEnvironmentVariable("MaxRetries", "12");
            Environment.SetEnvironmentVariable("MaxFailedBatches", "22");

            File.WriteAllText(Path.Combine(tempDirectory, "appsettings.json"), "{}");
            File.WriteAllText(Path.Combine(tempDirectory, "appsettings.Staging.json"),
                """
                {
                  "Lmt": {
                    "MaxRetries": "8",
                    "MaxFailedBatches": "18"
                  }
                }
                """);

            Directory.SetCurrentDirectory(tempDirectory);

            var configurationBuilder = new ConfigurationBuilder()
                .SetBasePath(tempDirectory);

            ApplicationConfigurations.ConfigureWorkerEnv(configurationBuilder, Array.Empty<string>());

            Assert.Equal(8, InvokeLmtConfigurationProviderIntMethod("GetMaxRetries"));
            Assert.Equal(18, InvokeLmtConfigurationProviderIntMethod("GetMaxFailedBatches"));
        }
        finally
        {
            RestoreCurrentDirectory(previousDirectory);
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", previousEnvironment);
            Environment.SetEnvironmentVariable("MaxRetries", previousMaxRetries);
            Environment.SetEnvironmentVariable("MaxFailedBatches", previousMaxFailedBatches);
            TryDeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public void LoadDotEnvFile_ShouldNotThrow_WhenEnvFileDoesNotExist()
    {
        var previousDirectory = Directory.GetCurrentDirectory();
        var tempDirectory = CreateTempDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDirectory);

            var exception = Record.Exception(InvokeLoadDotEnvFile);

            Assert.Null(exception);
        }
        finally
        {
            RestoreCurrentDirectory(previousDirectory);
            TryDeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public void LoadDotEnvFile_ShouldLoadVariables_WhenEnvFileExists()
    {
        var previousDirectory = Directory.GetCurrentDirectory();
        var previousValue = Environment.GetEnvironmentVariable("APP_CONFIG_TEST_KEY");
        var tempDirectory = CreateTempDirectory();

        try
        {
            File.WriteAllText(Path.Combine(tempDirectory, ".env"), "APP_CONFIG_TEST_KEY=from-dotenv");
            Environment.SetEnvironmentVariable("APP_CONFIG_TEST_KEY", null);
            Directory.SetCurrentDirectory(tempDirectory);

            InvokeLoadDotEnvFile();

            Assert.Equal("from-dotenv", Environment.GetEnvironmentVariable("APP_CONFIG_TEST_KEY"));
        }
        finally
        {
            RestoreCurrentDirectory(previousDirectory);
            Environment.SetEnvironmentVariable("APP_CONFIG_TEST_KEY", previousValue);
            TryDeleteDirectory(tempDirectory);
        }
    }

    private static string InvokeGetAppSettingsFileName()
    {
        var method = typeof(ApplicationConfigurations).GetMethod("GetEnvironmentAppSettingsFileName", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (string)method.Invoke(null, null)!;
    }

    private static void InvokeLoadDotEnvFile()
    {
        var method = typeof(ApplicationConfigurations).GetMethod("LoadDotEnvFile", BindingFlags.NonPublic | BindingFlags.Static)!;
        method.Invoke(null, null);
    }

    private static T GetPrivateStaticFieldValue<T>(string fieldName)
    {
        var field = typeof(ApplicationConfigurations).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static)!;
        return (T)field.GetValue(null)!;
    }

    private static int InvokeLmtConfigurationProviderIntMethod(string methodName)
    {
        var providerType = typeof(ApplicationConfigurations).Assembly.GetType("Blocks.Genesis.LmtConfigurationProvider")!;
        var method = providerType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)!;
        return (int)method.Invoke(null, null)!;
    }

    private static void SetPrivateStaticField(string fieldName, object? value)
    {
        var field = typeof(ApplicationConfigurations).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static)!;
        field.SetValue(null, value);
    }

    private static void RegisterApiPrerequisites(IServiceCollection services)
    {
        var cache = new Mock<ICacheClient>(MockBehavior.Strict);
        cache.Setup(c => c.CacheDatabase()).Returns(Mock.Of<IDatabase>());

        services.AddSingleton(Mock.Of<ITenants>());
        services.AddSingleton(cache.Object);
        services.AddHealthChecks();
        services.AddHttpContextAccessor();
        services.AddHttpClient();
    }

    private static string CreateTempDirectory()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"genesis-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        return tempDirectory;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static void RestoreCurrentDirectory(string previousDirectory)
    {
        if (!string.IsNullOrWhiteSpace(previousDirectory) && Directory.Exists(previousDirectory))
        {
            Directory.SetCurrentDirectory(previousDirectory);
            return;
        }

        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
    }
}