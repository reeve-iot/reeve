using System.Collections.Frozen;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans.Runtime;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Outage;
using Reeve.PluginDeployment;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.AdapterCluster;

[Collection("InfrastructureIntegration")]
public sealed class AdapterOutageAcrossSilosTests : IAsyncLifetime
{
    private const string Group = "test-plugin";
    private const string Version = "1.0.0";
    private const string AdapterWorkload = "adapter";

    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PassPeriod = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2031, 5, 4, 3, 2, 1, TimeSpan.Zero));
    private readonly Guid pluginInstanceId = Guid.NewGuid();
    private readonly Guid workloadId = Guid.NewGuid();
    private readonly Guid deviceId = Guid.NewGuid();

    private ReeveDbContext database = null!;
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        database = await TestDbContextFactory.CreateAsync();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            database, deviceId, "lamp", "Lamp", "Switch", null, DeviceAvailability.Online, clock.GetUtcNow(), pluginInstanceId);
        await database.SaveChangesAsync();
        cluster = await BackendTestCluster.StartAsync(3, new SiloSetup { Services = AddOutage, Clock = clock });
    }

    public async ValueTask DisposeAsync()
    {
        await cluster.DisposeAsync();
        await database.DisposeAsync();
    }

    [Fact]
    public async Task The_devices_of_an_adapter_that_stays_away_become_offline_after_the_grace_and_not_before()
    {
        await LoseTheAdapterAsync();
        await PassAsync();

        await PassAsync();
        await PassAsync();
        (await AvailabilityAsync()).Should().Be(DeviceAvailability.Online);

        await PassAsync();
        (await AvailabilityAsync()).Should().Be(DeviceAvailability.Offline);
    }

    [Fact]
    public async Task The_devices_still_become_offline_when_the_silo_that_counts_the_grace_is_killed_half_way()
    {
        await LoseTheAdapterAsync();
        await PassAsync();
        await PassAsync();
        var counting = await CountingSiloAsync();

        await cluster.KillAsync(cluster.Silos.Single(silo => silo.Address.Equals(counting)));

        await CountsOnAnotherSiloAsync(counting!);
        await PassAsync();
        await PassAsync();
        (await AvailabilityAsync()).Should().Be(DeviceAvailability.Online);

        await PassAsync();
        (await AvailabilityAsync()).Should().Be(DeviceAvailability.Offline);
    }

    private async Task LoseTheAdapterAsync()
    {
        await using (new TestAdapter(workloadId, cluster.Silos[0].Gateway()))
        {
            await cluster.EverySiloFindsAsync(workloadId, cluster.Silos[0]);
            await Spin.UntilAsync(async () => await LastPassAsync() is not null, Generous, "no silo looks for absent adapters");
            await PassAsync();
        }

        await cluster.NoSiloFindsAsync(workloadId);
    }

    private async Task PassAsync()
    {
        clock.Advance(PassPeriod);
        await Spin.UntilAsync(
            async () => await LastPassAsync() == clock.GetUtcNow(), Generous, "the pass for absent adapters did not follow the clock");
    }

    private Task CountsOnAnotherSiloAsync(SiloAddress killed) =>
        Spin.UntilAsync(
            async () => await LastPassAsync() is not null && await CountingSiloAsync() is { } counting && !counting.Equals(killed),
            Generous,
            "no other silo took over the pass for absent adapters");

    private IGrainFactory Grains => cluster.Silos[0].Grains;

    private IAdapterOutageGrain Singleton => Grains.GetGrain<IAdapterOutageGrain>(0);

    private async Task<SiloAddress?> CountingSiloAsync() =>
        await Grains.GetGrain<IManagementGrain>(0).GetActivationAddress(Singleton);

    private async Task<DateTimeOffset?> LastPassAsync()
    {
        try
        {
            return (await Singleton.Report()).SingleOrDefault()?.LastSuccess;
        }
        catch (OrleansException)
        {
            return null;
        }
    }

    private async Task<DeviceAvailability> AvailabilityAsync() =>
        (await database.LogicalDevices.AsNoTracking().Include(device => device.Sources).SingleAsync(device => device.Id == deviceId)).Availability;

    private void AddOutage(IServiceCollection services)
    {
        services.AddAdapterSessions();
        services.AddIngestViewCaching();
        services.AddScoped(provider => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(database.Database.GetConnectionString())
            .WithIngestViewCaching(provider)
            .WithApplicationServices()
            .Options));
        services.AddSingleton(Substitute.For<ILogicalDeviceRealtimeNotifier>());
        services.AddSingleton(Substitute.For<IDeviceRealtimeNotifier>());
        services.AddSingleton(Options.Create(new AutomationFreshnessOptions()));
        GateTestKit.AddGate(services);
        services.AddSingleton<IActiveSourceSwitches, RecordingSourceSwitches>();
        services.AddScoped<IPluginInstanceOutage, PluginInstanceOutage>();

        AddInstalledAdapter(services);
        services.AddSingleton<AdapterSessionManifestMemo>();
        services.AddScoped<IAdapterSessionPresence, AdapterSessionPresence>();
        services.AddSingleton<IConfigView<PluginConfig>>(new FakeConfigView<PluginConfig>(EnabledInstance()));
        services.AddSingleton<IConfigView<DeploymentState>>(new FakeConfigView<DeploymentState>(DeploymentStates.Of(
            workloads: [WorkloadInstance.Create(workloadId, pluginInstanceId, Group, AdapterWorkload, clock.GetUtcNow()).Deployed()],
            groups: [new InstalledGroup(Group, "source", Version)])));
        services.AddSingleton<ISessionOutagePass, SessionOutagePass>();
        services.AddBackendSiloService<ISessionOutagePass>();
        services.AddHomeSingleton<IAdapterOutageGrain>();
    }

    private PluginConfig EnabledInstance() => new(
        1,
        new PluginInstanceState(new Dictionary<Guid, PluginInstanceRowState> { [pluginInstanceId] = new("adapter", true, 1, "Adapter") }.ToFrozenDictionary()),
        new PluginPoolAssignmentState(FrozenDictionary<string, string>.Empty),
        new PluginTypeState(FrozenDictionary<string, PluginTypeEntry>.Empty),
        new PluginGrantState(FrozenDictionary<string, PluginGrantTypeState>.Empty),
        new PluginPoolState(FrozenDictionary<string, string>.Empty, FrozenDictionary<string, string>.Empty));

    private void AddInstalledAdapter(IServiceCollection services)
    {
        var installedAt = clock.GetUtcNow();
        var manifest = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads =
            [
                new WorkloadManifest
                {
                    Id = AdapterWorkload,
                    DisplayName = AdapterWorkload,
                    Image = new WorkloadImage { Ref = "registry.example/adapter", Digest = "sha256:" + new string('a', 64) },
                    Kind = WorkloadKind.SingleNode,
                    Health = new WorkloadHealth { Mode = ReeveHealthModes.AdapterSession },
                },
            ],
        };
        var instances = Substitute.For<IWorkloadInstanceRepository>();
        instances.ListByPluginInstanceAsync(pluginInstanceId, Arg.Any<CancellationToken>())
            .Returns([WorkloadInstance.Create(workloadId, pluginInstanceId, Group, AdapterWorkload, installedAt)]);
        var groups = Substitute.For<IWorkloadGroupRepository>();
        groups.GetAsync(Group, Arg.Any<CancellationToken>()).Returns(WorkloadGroup.Record(Group, "source", Version, installedAt));
        var manifests = Substitute.For<IWorkloadGroupManifestSource>();
        manifests.GetAvailableAsync(Group, Arg.Any<CancellationToken>())
            .Returns(new AvailableGroupManifestRead { HighestAvailable = manifest });
        manifests.GetAtVersionAsync("source", Group, Version, Arg.Any<CancellationToken>()).Returns(new GroupManifestRead(manifest, false));
        services.AddSingleton(instances);
        services.AddSingleton(groups);
        services.AddSingleton(manifests);
    }
}
