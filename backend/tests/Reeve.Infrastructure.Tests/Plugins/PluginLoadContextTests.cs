using System.Reflection;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginLoadContextTests
{
    [Fact]
    public void SharedAssemblyNames_DoesNotContain_InfrastructureDomainOrApplication()
    {
        var type = typeof(PluginLoadContext);
        var field = type.GetField(
            "SharedAssemblyNames",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        field.Should().NotBeNull("SharedAssemblyNames field must exist");

        var shared = (string[])field.GetValue(null)!;

        shared.Should().NotContain("Reeve.Infrastructure",
            because: "infra layer exposes DbContext and auth services — plugins must not access them directly");
        shared.Should().NotContain("Reeve.Domain",
            because: "domain entities are EF Core types — plugins should use Contracts/PluginAbstractions DTOs");
        shared.Should().NotContain("Reeve.Application.Abstractions",
            because: "this assembly does not exist (namespace only)");
        shared.Should().NotContain("Reeve.Application",
            because: "ISystemAlertSubscriber, ISystemAlertBus and RepairsIssueRaisedEvent live in " +
                     "PluginAbstractions.Alerts, so Application is not part of the plugin allowlist");
    }

    [Fact]
    public void SharedAssemblyNames_Contains_RequiredContractAssemblies()
    {
        var type = typeof(PluginLoadContext);
        var field = type.GetField(
            "SharedAssemblyNames",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var shared = (string[])field.GetValue(null)!;

        shared.Should().Contain("Reeve.PluginAbstractions",
            because: "plugins implement interfaces from this assembly (including ISystemAlertSubscriber)");
        shared.Should().Contain("Reeve.Contracts",
            because: "plugins exchange DTOs via this assembly");
    }

    [Fact]
    public void ShouldUseDefaultContext_ReturnsFalse_ForInfrastructureAndDomain()
    {
        var type = typeof(PluginLoadContext);
        var method = type.GetMethod(
            "ShouldUseDefaultContext",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        method.Should().NotBeNull("ShouldUseDefaultContext must exist as private static helper");

        var infraResult = (bool)method.Invoke(null, ["Reeve.Infrastructure"])!;
        infraResult.Should().BeFalse("Infrastructure must NOT be in the shared context allowlist");

        var domainResult = (bool)method.Invoke(null, ["Reeve.Domain"])!;
        domainResult.Should().BeFalse("Domain must NOT be in the shared context allowlist");

        var deadResult = (bool)method.Invoke(null, ["Reeve.Application.Abstractions"])!;
        deadResult.Should().BeFalse("'Application.Abstractions' is not an assembly and is not in the allowlist");

        var appResult = (bool)method.Invoke(null, ["Reeve.Application"])!;
        appResult.Should().BeFalse("Application is not in the allowlist; " +
            "ISystemAlertSubscriber lives in PluginAbstractions.Alerts");
    }

    [Fact]
    public void ShouldUseDefaultContext_ReturnsTrue_ForAllowedSharedAssemblies()
    {
        var type = typeof(PluginLoadContext);
        var method = type.GetMethod(
            "ShouldUseDefaultContext",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        ((bool)method.Invoke(null, ["Reeve.PluginAbstractions"])!).Should().BeTrue();
        ((bool)method.Invoke(null, ["Reeve.Contracts"])!).Should().BeTrue();
    }

    [Fact]
    public void ShouldUseDefaultContext_ReturnsTrue_ForLoggingAbstractions()
    {
        var type = typeof(PluginLoadContext);
        var method = type.GetMethod(
            "ShouldUseDefaultContext",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        ((bool)method.Invoke(null, ["Microsoft.Extensions.Logging.Abstractions"])!).Should().BeTrue(
            because: "ILogger crosses the shared IPluginHostServices contract; an isolated copy splits its identity");
    }
}
