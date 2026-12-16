#pragma warning disable CA1707, CA2007 // same naming and await style as the middleware tests next to this file
using Blocks.Genesis;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XUnitTest.TestDoubles;

namespace XUnitTest.Middlewares;

public class RootTenantGuardSettingsTests
{
    [Fact]
    public void Resolve_DefaultsToAudit_WhenTheVariableIsMissing()
    {
        var logger = new RecordingLogger<RootTenantGuardSettingsTests>();

        var settings = RootTenantGuardSettings.Resolve(logger, _ => null);

        Assert.Equal(RootTenantGuardMode.Audit, settings.Mode);
        Assert.Equal(RootTenantGuardSettings.DefaultSource, settings.Source);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal("Root tenant guard mode resolved. Mode=Audit Source=default", entry.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Resolve_DefaultsToAudit_WhenTheVariableIsBlank(string value)
    {
        var logger = new RecordingLogger<RootTenantGuardSettingsTests>();

        var settings = RootTenantGuardSettings.Resolve(logger, _ => value);

        Assert.Equal(RootTenantGuardMode.Audit, settings.Mode);
        Assert.Equal(RootTenantGuardSettings.DefaultSource, settings.Source);
        Assert.Empty(logger.At(LogLevel.Warning));
    }

    [Theory]
    [InlineData("Block")]
    [InlineData("Enforced")]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("2")]
    public void Resolve_FallsBackToAuditWithAWarning_WhenTheValueIsInvalid(string value)
    {
        var logger = new RecordingLogger<RootTenantGuardSettingsTests>();

        var settings = RootTenantGuardSettings.Resolve(logger, _ => value);

        Assert.Equal(RootTenantGuardMode.Audit, settings.Mode);
        Assert.Equal(RootTenantGuardSettings.DefaultSource, settings.Source);
        var warning = Assert.Single(logger.At(LogLevel.Warning));
        Assert.Equal("Root tenant guard mode from RootTenantGuardMode is not Off, Audit or Enforce; using Audit.", warning.Message);
    }

    [Theory]
    [InlineData("Off", RootTenantGuardMode.Off)]
    [InlineData("off", RootTenantGuardMode.Off)]
    [InlineData("Audit", RootTenantGuardMode.Audit)]
    [InlineData("AUDIT", RootTenantGuardMode.Audit)]
    [InlineData("Enforce", RootTenantGuardMode.Enforce)]
    [InlineData(" enforce ", RootTenantGuardMode.Enforce)]
    public void Resolve_ReadsTheModeFromTheEnvironment(string value, RootTenantGuardMode expected)
    {
        string? requested = null;
        var logger = new RecordingLogger<RootTenantGuardSettingsTests>();

        var settings = RootTenantGuardSettings.Resolve(logger, name =>
        {
            requested = name;
            return value;
        });

        Assert.Equal("RootTenantGuardMode", requested);
        Assert.Equal(BlocksConstants.RootTenantGuardModeEnvironmentVariable, requested);
        Assert.Equal(expected, settings.Mode);
        Assert.Equal(RootTenantGuardSettings.EnvironmentSource, settings.Source);
        Assert.Empty(logger.At(LogLevel.Warning));
    }

    [Fact]
    public void Resolve_WorksWithoutALogger()
    {
        var settings = RootTenantGuardSettings.Resolve(readEnvironment: _ => "Enforce");

        Assert.Equal(RootTenantGuardMode.Enforce, settings.Mode);
    }

    [Fact]
    public void DefaultMode_IsAudit()
    {
        Assert.Equal(RootTenantGuardMode.Audit, default(RootTenantGuardMode));
    }

    [Fact]
    public void Constructor_RejectsANullSource()
    {
        Assert.Throws<ArgumentNullException>(() => new RootTenantGuardSettings(RootTenantGuardMode.Off, null!));
    }

    [Fact]
    public void AddRootTenantGuard_RegistersTheSettingsOnce()
    {
        var services = new ServiceCollection();

        services.AddRootTenantGuard(_ => "Enforce");
        services.AddRootTenantGuard(_ => "Off");

        Assert.Single(services, d => d.ServiceType == typeof(RootTenantGuardSettings));
        using var provider = services.BuildServiceProvider();
        Assert.Equal(RootTenantGuardMode.Enforce, provider.GetRequiredService<RootTenantGuardSettings>().Mode);
    }

    [Fact]
    public void AddRootTenantGuard_RejectsNullServices()
    {
        Assert.Throws<ArgumentNullException>(() => RootTenantGuardExtensions.AddRootTenantGuard(null!));
    }

    [Fact]
    public void UseRootTenantGuard_RejectsANullBuilder()
    {
        Assert.Throws<ArgumentNullException>(() => RootTenantGuardExtensions.UseRootTenantGuard(null!));
    }

    [Fact]
    public void UseRootTenantGuard_ResolvesTheModeWhenNoneIsRegistered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Moq.Mock.Of<ITenants>());
        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);

        app.UseRootTenantGuard();

        Assert.NotNull(app.Build());
    }
}
