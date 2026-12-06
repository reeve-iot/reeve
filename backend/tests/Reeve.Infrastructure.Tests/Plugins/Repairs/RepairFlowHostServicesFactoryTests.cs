using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Repairs;

public sealed class RepairFlowHostServicesFactoryTests
{
    [Fact]
    public async Task Repair_host_services_use_an_empty_request_when_grant_resolution_throws()
    {
        const string typeId = "test-marketplace-plugin";
        var pluginFactory = Substitute.For<IPluginFactory>();
        pluginFactory.PluginTypeId.Returns(typeId);
        pluginFactory.RequestedPermissions.Returns([PluginPermissions.DevicesRead]);
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory> { [typeId] = pluginFactory }, new DiscoveryMatcherIndex([]));
        var database = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        database.Dispose();
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        services.AddSingleton(database);
        using var provider = services.BuildServiceProvider();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPluginTypeIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(typeId);
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        PluginHostServicesContext? captured = null;
        hostFactory.CreateAsync(Arg.Do<PluginHostServicesContext>(context => captured = context), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Substitute.For<IPluginHostServices>()));
        var systemUserResolver = Substitute.For<IPluginSystemUserResolver>();
        systemUserResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        var factory = new RepairFlowHostServicesFactory(provider.GetRequiredService<IServiceScopeFactory>(), instanceManager,
            hostFactory, systemUserResolver, NullLoggerFactory.Instance, Substitute.For<ISystemClock>());

        await factory.CreateAsync(Guid.NewGuid());

        captured.Should().NotBeNull();
        captured!.Requested.Codes.Should().BeEmpty();
    }

    [Fact]
    public async Task Repair_host_services_say_the_id_is_a_plugin_instance()
    {
        const string typeId = "test-marketplace-plugin";
        var pluginFactory = Substitute.For<IPluginFactory>();
        pluginFactory.PluginTypeId.Returns(typeId);
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory> { [typeId] = pluginFactory }, new DiscoveryMatcherIndex([]));
        var database = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        services.AddSingleton(database);
        using var provider = services.BuildServiceProvider();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPluginTypeIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(typeId);
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        PluginHostServicesContext? captured = null;
        hostFactory.CreateAsync(Arg.Do<PluginHostServicesContext>(context => captured = context), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Substitute.For<IPluginHostServices>()));
        var systemUserResolver = Substitute.For<IPluginSystemUserResolver>();
        systemUserResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        var factory = new RepairFlowHostServicesFactory(provider.GetRequiredService<IServiceScopeFactory>(), instanceManager,
            hostFactory, systemUserResolver, NullLoggerFactory.Instance, Substitute.For<ISystemClock>());
        var instanceId = Guid.NewGuid();

        await factory.CreateAsync(instanceId);

        captured.Should().NotBeNull();
        captured!.Flow.Should().Be(PluginHostServicesFlow.Repair);
        captured.PluginInstanceId.Should().Be(instanceId);
    }
}
