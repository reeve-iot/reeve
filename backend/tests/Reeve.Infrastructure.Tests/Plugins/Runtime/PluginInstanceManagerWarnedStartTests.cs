using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceManagerWarnedStartTests : PluginInstanceManagerExitTestBase
{
    private static readonly Reeve.PluginPackaging.SemVer Floor = new(LoadedSdkVersion.Current.Major, LoadedSdkVersion.Current.Minor + 5, 0);
    private readonly string _database = "warned_start_" + Guid.NewGuid().ToString("N");
    private readonly IPluginInstanceRowStore _rows = Substitute.For<IPluginInstanceRowStore>();

    public PluginInstanceManagerWarnedStartTests() =>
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

    private const string InstalledEntry = "/plugins/acme.dll";

    private static Reeve.Tests.Shared.ScriptedPooledTypes Selecting(Reeve.PluginAbstractions.IPluginFactory factory) =>
        new((_, _) => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Selected(factory, null));

    private sealed class UnmetFloorPaths(Reeve.PluginPackaging.SemVer floor) : IPluginAssemblyPaths
    {
        public PluginAssemblyPathSelection Resolve(string pluginTypeId) =>
            new PluginAssemblyPathSelection.Resolved(InstalledEntry, null, false) { UnmetFloor = new UnmetSdkFloor(floor, Reeve.Application.Versioning.LoadedSdkVersion.Current) };

        public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => (null, false);
    }

    private static StubFactory FailingToStart() => new()
    {
        Plugin = new StubPlugin { StartThrows = new MissingMethodException("Method not found: 'Reeve.PluginAbstractions.IPluginHostServices.Devices'.") },
    };

    [Fact]
    public async Task A_start_that_fails_after_a_compatibility_warning_is_reported_as_a_host_upgrade()
    {
        AssemblyPathsOverride = new UnmetFloorPaths(Floor);
        var manager = NewManager(pooledTypes: Selecting(FailingToStart()));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().StartWith("sdk_too_old").And.Contain(Floor.ToString()).And.Contain("Method not found");
        manager.GetHostUpgradeRequired(_instanceId).Should().Be(failed.Reason);
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Faulted);
    }

    [Fact]
    public async Task A_start_that_fails_with_no_compatibility_warning_keeps_its_own_reason()
    {
        var manager = NewManager(FailingToStart());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().StartWith("Method not found");
        manager.GetHostUpgradeRequired(_instanceId).Should().BeNull();
    }

    [Fact]
    public async Task A_warned_start_that_succeeds_needs_no_remedy()
    {
        AssemblyPathsOverride = new UnmetFloorPaths(Floor);
        var manager = NewManager(pooledTypes: Selecting(new StubFactory()));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        manager.GetHostUpgradeRequired(_instanceId).Should().BeNull();
    }

    private sealed class SwitchablePaths : IPluginAssemblyPaths
    {
        public PluginAssemblyPathSelection Selection { get; set; } = new PluginAssemblyPathSelection.Resolved(InstalledEntry, null, false);

        public PluginAssemblyPathSelection Resolve(string pluginTypeId) => Selection;

        public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => (null, false);
    }

    private static PluginAssemblyPathSelection.Refused RefusedFor(Reeve.PluginPackaging.SemVer? floor)
    {
        var verdict = SdkCompatibility.Judge(LoadedSdkVersion.Current, floor);
        verdict.IsCompatible.Should().BeFalse();
        return new PluginAssemblyPathSelection.Refused(
            new PluginEntry.Refused(PluginEntryRefusal.SdkIncompatible, RequiredSdkVersion: floor, Verdict: verdict), "1.0.0");
    }

    [Fact]
    public async Task A_start_refused_for_a_floor_a_host_upgrade_cures_asks_for_the_upgrade()
    {
        AssemblyPathsOverride = new SwitchablePaths { Selection = RefusedFor(Floor) };
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.UpgradeHostCures.Should().BeTrue();
        manager.GetHostUpgradeRequired(_instanceId).Should().NotBeNull();
    }

    private sealed class RefusingTypes(bool upgradeCures) : Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes
    {
        public Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection FactoryAt(string pluginTypeId, string assemblyPath) =>
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Refused("sdk_too_old", "the plugin needs a newer SDK", RepeatsOnBoot: true)
            {
                UpgradeHostCures = upgradeCures,
            };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_whose_type_selection_is_refused_asks_for_the_upgrade_only_when_one_cures_it(bool upgradeCures)
    {
        AssemblyPathsOverride = new SwitchablePaths { Selection = new PluginAssemblyPathSelection.Resolved(InstalledEntry, "1.0.0", false) };
        var manager = NewManager(new StubFactory(), pooledTypes: new RefusingTypes(upgradeCures));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.UpgradeHostCures.Should().Be(upgradeCures);
        (manager.GetHostUpgradeRequired(_instanceId) is not null).Should().Be(upgradeCures);
    }

    [Fact]
    public async Task A_start_refused_for_a_missing_floor_asks_for_no_upgrade()
    {
        AssemblyPathsOverride = new SwitchablePaths { Selection = RefusedFor(null) };
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.UpgradeHostCures.Should().BeFalse();
        manager.GetHostUpgradeRequired(_instanceId).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reload_refused_for_the_floor_keeps_the_old_instance_and_names_the_remedy(bool upgradeCures)
    {
        var paths = new SwitchablePaths();
        AssemblyPathsOverride = paths;
        var manager = NewManager(pooledTypes: Selecting(new StubFactory()));
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();
        paths.Selection = RefusedFor(upgradeCures ? Floor : null);

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.UpgradeHostCures.Should().Be(upgradeCures);
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Running);
    }
}
