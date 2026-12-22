using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceManagerRefusedTypeTests : PluginInstanceManagerExitTestBase
{
    private readonly string _database = "refused_type_" + Guid.NewGuid().ToString("N");
    private readonly IPluginInstanceRowStore _rows = Substitute.For<IPluginInstanceRowStore>();

    public PluginInstanceManagerRefusedTypeTests() =>
        _rows.LoadForStartAsync(_instanceId, Arg.Any<PluginConfig?>(), Arg.Any<CancellationToken>())
            .Returns(new PluginInstanceRow(TypeId, true, 1));

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_database));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance));
        services.AddScoped(_ => _audit);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static NativePluginRefusal Refusal(bool upgradeCures) =>
        new(TypeId, "1.0.0", "sdk_too_old", "The plugin needs a newer SDK.") { UpgradeHostCures = upgradeCures };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_of_a_refused_type_fails_with_the_reason_and_asks_for_the_upgrade_only_when_one_cures_it(bool upgradeCures)
    {
        var manager = NewManager();
        Registry.Refuse(Refusal(upgradeCures));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().Contain("The plugin needs a newer SDK.");
        failed.UpgradeHostCures.Should().Be(upgradeCures);
        (manager.GetHostUpgradeRequired(_instanceId) is not null).Should().Be(upgradeCures);
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Faulted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reload_onto_a_refused_type_keeps_the_old_instance_and_names_the_remedy(bool upgradeCures)
    {
        var manager = NewManager(new StubFactory());
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();
        Registry.Unregister(TypeId);
        Registry.Refuse(Refusal(upgradeCures));

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.UpgradeHostCures.Should().Be(upgradeCures);
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Running);
    }
}
