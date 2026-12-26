#pragma warning disable CA1707 // test names use underscores, as the tests next to this file
using Blocks.Genesis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XUnitTest.MemberAccessChecks;

namespace XUnitTest.Middlewares;

/// <summary>Spec 6.1: the <c>MemberAccessMode</c> setting.</summary>
public class MemberAccessSettingsTests
{
    // H1, D5: missing or blank is Off, without a warning.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Resolve_MissingOrBlank_IsOffByDefault(string? value)
    {
        var logs = new RecordingLogger();

        var settings = MemberAccessSettings.Resolve(logs, _ => value);

        Assert.Equal(MemberAccessMode.Off, settings.Mode);
        Assert.Equal(MemberAccessSettings.DefaultSource, settings.Source);
        Assert.Empty(logs.WithId(8303));
        var line = Assert.Single(logs.WithId(8302));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("Mode=Off Source=default", line.Message);
    }

    [Theory]
    [InlineData("Off", MemberAccessMode.Off)]
    [InlineData("audit", MemberAccessMode.Audit)]
    [InlineData(" ENFORCE ", MemberAccessMode.Enforce)]
    [InlineData("Enforce", MemberAccessMode.Enforce)]
    public void Resolve_KnownValue_IgnoresCase(string value, MemberAccessMode expected)
    {
        var logs = new RecordingLogger();

        var settings = MemberAccessSettings.Resolve(logs, name => name == "MemberAccessMode" ? value : null);

        Assert.Equal(expected, settings.Mode);
        Assert.Equal(MemberAccessSettings.EnvironmentSource, settings.Source);
        Assert.Contains($"Mode={expected} Source=environment", Assert.Single(logs.WithId(8302)).Message);
    }

    // C13, example 12: an unknown value is Off with one warning that names the variable, never the value.
    [Theory]
    [InlineData("enforced")]
    [InlineData("2")]
    [InlineData("secret-looking-value")]
    public void Resolve_UnknownValue_IsOffWithOneWarningWithoutTheValue(string value)
    {
        var logs = new RecordingLogger();

        var settings = MemberAccessSettings.Resolve(logs, _ => value);

        Assert.Equal(MemberAccessMode.Off, settings.Mode);
        var warning = Assert.Single(logs.WithId(8303));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("MemberAccessMode", warning.Message);
        Assert.DoesNotContain(value, warning.Message);
    }

    [Fact]
    public void Resolve_ReadsTheProcessEnvironmentByDefault()
    {
        var settings = MemberAccessSettings.Resolve();

        Assert.NotNull(settings);
        Assert.Equal("MemberAccessMode", BlocksConstants.MemberAccessModeEnvironmentVariable);
    }

    [Fact]
    public void Constructor_RejectsNullSource()
    {
        Assert.Throws<ArgumentNullException>(() => new MemberAccessSettings(MemberAccessMode.Audit, null!));
    }

    [Fact]
    public void ModeValues_AreStable()
    {
        Assert.Equal(0, (int)MemberAccessMode.Off);
        Assert.Equal(1, (int)MemberAccessMode.Audit);
        Assert.Equal(2, (int)MemberAccessMode.Enforce);
    }

    // 6.4: settings and IMemberAccess are registered whatever the mode; nothing is read by registering.
    [Theory]
    [InlineData(null)]
    [InlineData("Enforce")]
    public void AddMemberAccess_RegistersSettingsAndServiceWhateverTheMode(string? mode)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Moq.Mock.Of<IDbContextProvider>());
        services.AddSingleton(Moq.Mock.Of<IBlocksSecret>());
        services.AddSingleton(Moq.Mock.Of<IKeyValueStore>());

        services.AddMemberAccess(_ => mode);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(mode is null ? MemberAccessMode.Off : MemberAccessMode.Enforce, provider.GetRequiredService<MemberAccessSettings>().Mode);
        Assert.IsType<MemberAccessService>(provider.GetRequiredService<IMemberAccess>());
        Assert.Null(provider.GetRequiredService<FeatureGuardListLoader>().Current);
    }

    [Fact]
    public void AddMemberAccess_KeepsAServiceOwnRegistration()
    {
        var own = new MemberAccessSettings(MemberAccessMode.Audit, "service");
        var services = new ServiceCollection();
        services.AddSingleton(own);

        services.AddMemberAccess(_ => "Enforce");
        using var provider = services.BuildServiceProvider();

        Assert.Same(own, provider.GetRequiredService<MemberAccessSettings>());
    }

    [Fact]
    public void AddMemberAccess_RejectsNullServices()
    {
        Assert.Throws<ArgumentNullException>(() => MemberAccessExtensions.AddMemberAccess(null!));
    }
}
