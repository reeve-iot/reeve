using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceManagerWarnedStartTests : PluginInstanceManagerExitTestBase
{
    private static readonly Reeve.PluginPackaging.SemVer Floor = new(LoadedSdkVersion.Current.Major, LoadedSdkVersion.Current.Minor + 5, 0);
    private readonly string _database = "warned_start_" + Guid.NewGuid().ToString("N");
    private readonly IPluginInstanceRowStore _rows = Substitute.For<IPluginInstanceRowStore>();

    public PluginInstanceManagerWarnedStartTests() =>
        _rows.LoadForStartAsync(_instanceId, Arg.Any<Reeve.Cluster.IGeneration?>(), Arg.Any<CancellationToken>())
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

    private sealed class UnmetFloorPaths(Reeve.PluginPackaging.SemVer floor) : IPluginAssemblyPaths
    {
        public PluginAssemblyPathSelection Resolve(string pluginTypeId) =>
            new PluginAssemblyPathSelection.Resolved("", null, false) { UnmetFloor = floor };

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
        var manager = NewManager(FailingToStart());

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
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        manager.GetHostUpgradeRequired(_instanceId).Should().BeNull();
    }
}
