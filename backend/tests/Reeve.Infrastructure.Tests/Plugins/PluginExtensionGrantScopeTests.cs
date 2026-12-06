using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginExtensionGrantScopeTests
{
    [Fact]
    public async Task The_host_services_of_a_type_scope_say_its_derived_id_is_no_plugin_instance()
    {
        PluginHostServicesContext? captured = null;
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Do<PluginHostServicesContext>(context => captured = context), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Substitute.For<IPluginHostServices>()));
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        var services = new ServiceCollection();
        services.AddSingleton(hostFactory);
        services.AddSingleton(resolver);
        using var provider = services.BuildServiceProvider();

        await PluginExtensionGrantScope.BuildForIdentityAsync(
            provider, "acme.thermostat", Guid.NewGuid(), PluginManifestPermissions.Empty, NullLogger.Instance, null, CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.PluginTypeId.Should().Be("acme.thermostat");
        captured.InstanceId.Should().Be(PluginExtensionGrantScope.DeriveInstanceId("acme.thermostat"));
        captured.PluginInstanceId.Should().BeNull("a type scope's id is a hash of the type, no row of plugin_instances");
    }
}
