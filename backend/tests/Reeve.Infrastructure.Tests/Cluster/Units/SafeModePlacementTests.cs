using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Tests.Shared;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Units;

public sealed class SafeModePlacementTests
{
    [Fact]
    public void A_safe_mode_host_is_offered_no_kind_that_needs_plugins_and_still_the_database_only_ones()
    {
        var kinds = LibraryKinds(Registered());
        var offered = Offered(kinds, safeMode: true);

        offered.Should().NotContain([TriggerHostOwnedUnit.Key, AlertDeliveryJob.Key, OAuthTokenRefreshOwnedUnit.Key],
            "the trigger host arms nothing in safe mode and an alert sink resolves to no plugin there");
        offered.Should().NotContain(ConfigFlowReconciliationJob.Key,
            "its end-of-flow hook resolves the flow's plugin type, which loads plugin code");
        offered.Should().Contain([CommandCleanupJob.Key, DeviceModelRetentionJob.Key],
            "database-only work still runs on a lone replica in safe mode");
    }

    [Fact]
    public void A_normal_host_is_offered_every_kind()
    {
        var kinds = LibraryKinds(Registered());

        Offered(kinds, safeMode: false).Should().BeEquivalentTo(kinds.Keys);
    }

    [Fact]
    public async Task A_host_advertises_the_applied_snapshot_capability()
    {
        var capabilities = new RecordingCapabilities();

        await new AppliedSnapshotCapabilityAdvertiser(capabilities).StartingAsync(CancellationToken.None);

        capabilities.Current.Should().Equal(AppliedSnapshotCapability.Name);
    }

    private static IReadOnlyList<string> Offered(IReadOnlyDictionary<string, EligibilityFilter> kinds, bool safeMode)
    {
        var advertised = kinds.Keys.Select(ClusterCapabilities.ForUnit).Append(AppliedSnapshotCapability.Name);
        var all = (safeMode ? advertised.Append(SafeModeCapability.Name) : advertised).ToArray();
        return [.. kinds.Where(kind => kind.Value.IsEligible(all)).Select(kind => kind.Key)];
    }

    private static IReadOnlyDictionary<string, EligibilityFilter> LibraryKinds(IServiceCollection services)
    {
        var reeve = services.Select(d => d.ImplementationInstance).OfType<ReeveUnitKind>().Select(k => k.Kind).ToHashSet();
        var kinds = new Dictionary<string, EligibilityFilter>(StringComparer.Ordinal);
        foreach (var record in services.Select(d => d.ImplementationInstance).Where(i => i?.GetType().Name == "UnitKind"))
        {
            var kind = (string)record!.GetType().GetProperty("Kind")!.GetValue(record)!;
            var options = record.GetType().GetProperty("Options")!.GetValue(record)!;
            if (reeve.Contains(kind))
            {
                kinds[kind] = (EligibilityFilter)options.GetType().GetProperty("Eligibility")!.GetValue(options)!;
            }
        }

        kinds.Keys.Should().BeEquivalentTo(reeve, "every Reeve kind has its record in the library");
        return kinds;
    }

    private static ServiceCollection Registered()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        return services;
    }

    private sealed class RecordingCapabilities : IClusterCapabilities
    {
        public IReadOnlyList<string> Current { get; private set; } = [];

        public int Sets { get; private set; }

        public Task SetAsync(IEnumerable<string> capabilities, CancellationToken cancellationToken = default)
        {
            Current = [.. capabilities];
            Sets++;
            return Task.CompletedTask;
        }
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }
}
