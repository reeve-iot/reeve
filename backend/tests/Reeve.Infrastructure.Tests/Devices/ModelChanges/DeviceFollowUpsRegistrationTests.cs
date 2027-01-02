using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Geofences.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceFollowUpsRegistrationTests : IAsyncLifetime
{
    private const int AsksAtStart = 7;

    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    private readonly Channel<string> asked = Channel.CreateUnbounded<string>();
    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly FakeConfigView<DeviceState> devices = new(DeviceState.Load([]));
    private readonly FakeConfigView<ReferenceState> references = new(References("Evening"));
    private readonly FakeConfigView<AutomationState> automations = new(AutomationState.Build([], []));
    private readonly FakeConfigView<HelperState> helpers = new(HelperState.Load([], []));
    private readonly FakeConfigView<GeofenceState> geofences = new(new GeofenceState([]));
    private readonly FakePluginConfigView plugins = new();
    private readonly FakeConfigView<HomeConfig> home = new(HomeConfigGroup.Unset);
    private ServiceProvider services = null!;
    private IHostedService[] hosted = [];

    public async ValueTask InitializeAsync()
    {
        var maintenance = Substitute.For<IMaintenanceGrain>();
        maintenance.StartNowAsync(Arg.Any<string>()).Returns(call =>
        {
            asked.Writer.TryWrite(call.Arg<string>());
            return Task.CompletedTask;
        });
        cluster.Grains.GetGrain<IMaintenanceGrain>(0).Returns(maintenance);
        plugins.Publish();
        services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(cluster)
            .AddSingleton<IConfigView<DeviceState>>(devices)
            .AddSingleton<IConfigView<ReferenceState>>(references)
            .AddSingleton<IConfigView<AutomationState>>(automations)
            .AddSingleton<IConfigView<HelperState>>(helpers)
            .AddSingleton<IConfigView<GeofenceState>>(geofences)
            .AddSingleton<IConfigView<PluginConfig>>(plugins)
            .AddSingleton(new HomeConfigProvider(home, ManagedFeatureSet.None))
            .AddSingleton(Substitute.For<IBusinessEvents>())
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()))
            .AddDeviceFollowUps()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        hosted = [.. services.GetServices<IHostedService>()];
        foreach (var service in hosted)
        {
            await service.StartAsync(CancellationToken.None);
        }

        for (var ask = 0; ask < AsksAtStart; ask++)
        {
            await NextAskAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var service in hosted)
        {
            await service.StopAsync(CancellationToken.None);
        }

        await services.DisposeAsync();
    }

    [Fact]
    public async Task A_change_of_the_references_asks_for_the_follow_ups()
    {
        references.Publish(References("Night"));

        (await NextAskAsync()).Should().Be(DeviceFollowUpsStep.Name);
    }

    [Fact]
    public async Task A_change_of_the_automations_asks_for_the_follow_ups()
    {
        automations.Publish(AutomationState.Build([], []));

        (await NextAskAsync()).Should().Be(DeviceFollowUpsStep.Name);
    }

    [Fact]
    public async Task A_change_of_the_helpers_asks_for_the_follow_ups()
    {
        helpers.Publish(HelperState.Load([new HelperRow(Guid.NewGuid(), "h", null)], []));

        (await NextAskAsync()).Should().Be(DeviceFollowUpsStep.Name);
    }

    [Fact]
    public async Task A_change_of_the_geofences_asks_for_the_follow_ups()
    {
        geofences.Publish(new GeofenceState([]));

        (await NextAskAsync()).Should().Be(DeviceFollowUpsStep.Name);
    }

    [Fact]
    public async Task A_change_of_the_installed_plugins_asks_for_the_follow_ups()
    {
        plugins.Publish(types: PluginTypeState.Build([]));

        (await NextAskAsync()).Should().Be(DeviceFollowUpsStep.Name);
    }

    [Fact]
    public async Task A_change_of_the_home_asks_for_the_follow_ups()
    {
        home.Publish(HomeConfigGroup.Unset with { Latitude = 1, Longitude = 2 });

        (await NextAskAsync()).Should().Be(DeviceFollowUpsStep.Name);
    }

    [Fact]
    public async Task A_change_of_the_devices_asks_for_the_follow_ups()
    {
        devices.Publish(DeviceState.Load([new DeviceRow(Guid.NewGuid(), "Lamp", "Light", null, [])]));

        (await NextAskAsync()).Should().Be(DeviceFollowUpsStep.Name);
    }

    [Fact]
    public async Task A_request_before_the_backend_cluster_started_is_left_to_be_tried_again()
    {
        var starting = Substitute.For<IBackendCluster>();
        starting.Grains.Returns(_ => throw new WorkflowHostStartingException("starting"));

        var ask = () => new DeviceFollowUpsRequest(starting).AskAsync();

        await ask.Should().ThrowAsync<ConfigWorkUnfinishedException>();
    }

    private async Task<string> NextAskAsync()
    {
        using var limit = new CancellationTokenSource(Hang);
        return await asked.Reader.ReadAsync(limit.Token);
    }

    private static ReferenceState References(string scene) =>
        new([], [new ReferencingScene(Guid.Empty, scene)], [], [], [], []);
}
