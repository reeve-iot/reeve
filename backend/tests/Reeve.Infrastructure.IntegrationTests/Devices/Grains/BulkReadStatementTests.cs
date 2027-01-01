using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class BulkReadStatementTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly LiveDeviceWorld world = new();

    public ValueTask InitializeAsync() => world.InitializeAsync();

    public ValueTask DisposeAsync() => world.DisposeAsync();

    [Fact]
    public async Task A_warm_bulk_read_and_a_warm_single_read_of_a_hundred_devices_run_no_statement()
    {
        var devices = await SeedAsync(100);
        var userId = await world.SeedMemberAsync();
        await using var services = world.Services(world.States);
        await using var database = world.Database();
        var service = Warmable(database, services);
        Guid[] ids = [.. devices.Select(device => device.DeviceId)];
        await service.GetTypedDevicesBulkAsync(userId, ids);
        var before = Statements();

        var bulk = await service.GetTypedDevicesBulkAsync(userId, ids);
        var single = await service.GetTypedDeviceAsync(userId, ids[0]);

        bulk.Should().HaveCount(100);
        single.Capabilities.Should().ContainSingle();
        Statements().Should().Be(before);
    }

    [Fact]
    public async Task A_cold_bulk_read_of_two_hundred_devices_loads_views_once_and_wakes_their_grains_in_two_rounds()
    {
        var devices = await SeedAsync(200);
        var userId = await world.SeedMemberAsync();
        await using var services = world.Services(world.States);
        await using var database = world.Database();
        var service = Warmable(database, services);
        Guid[] ids = [.. devices.Select(device => device.DeviceId)];
        var (ofReader, ofSilo) = (world.Commands.Count, world.SiloCommands.Count);
        world.SiloHold.HoldNext();

        var reading = service.GetTypedDevicesBulkAsync(userId, ids);
        await Spin.UntilAsync(
            () => Task.FromResult(world.Wakes.WaitingDevices == ids.Length - 1), Generous, "the other devices did not wait");
        world.SiloHold.Release();
        var bulk = await AnsweredAsync(reading, () => service.GetTypedDevicesBulkAsync(userId, ids));

        bulk.Should().HaveCount(200);
        (world.SiloCommands.Count - ofSilo).Should().Be(6);
        (world.Commands.Count - ofReader).Should().Be(2);
        var warm = Statements();
        (await service.GetTypedDevicesBulkAsync(userId, ids)).Should().HaveCount(200);
        Statements().Should().Be(warm);
    }

    private (int Reader, int Silo) Statements() => (world.Commands.Count, world.SiloCommands.Count);

    private static async Task<T> AnsweredAsync<T>(Task<T> first, Func<Task<T>> again)
    {
        var call = first;
        T? answer = default;
        await Spin.UntilAsync(
            async () =>
            {
                try
                {
                    answer = await call;
                    return true;
                }
                catch (TimeoutException)
                {
                    call = again();
                    return false;
                }
            },
            Generous,
            "the devices did not answer");
        return answer!;
    }

    private async Task<SeededDevice[]> SeedAsync(int count)
    {
        var devices = new List<SeededDevice> { await world.SeedAsync(TestLamps.Light(), TestLamps.Descriptor()) };
        while (devices.Count < count)
        {
            devices.Add(await world.SeedAsync(
                TestLamps.Light(), TestLamps.Descriptor(), pluginInstanceId: devices[0].PluginInstanceId));
        }

        await using var database = world.Database();
        foreach (var device in devices)
        {
            await DeviceCapabilityRows.UpsertAsync(
                database, device.DeviceId, [new DeviceCapabilityDefinition("light.isOn", "Power", true, null, null)],
                CancellationToken.None);
        }

        return [.. devices];
    }

    private DeviceService Warmable(ReeveDbContext database, IServiceProvider services)
    {
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var deviceState = new SettableConfigView<DeviceState>(TestDeviceServices.ReadDeviceState(scopes));
        var plugins = new FakePluginConfigView();
        plugins.Publish();
        var access = AccessViews.Of(AccessViews.Read(database));
        var accessor = Anonymous();
        var accessContexts = new DeviceAccessContextProvider(
            access, world.Authorization(database), accessor, HomeConfigs.Default,
            NullLogger<DeviceAccessContextProvider>.Instance);
        return TestDeviceServices.Create(
            database,
            world.Clock,
            commandLog: world.CommandLog,
            accessor: accessor,
            accessContexts: accessContexts,
            liveStates: world.States,
            pluginConfig: plugins,
            deviceState: deviceState,
            access: access,
            ingestViews: new DeviceIngestViewCache(
                scopes, world.Clock, new FakeClusterBus(), new DeviceIngestViewPending(), deviceState));
    }

    private static ICurrentUserAccessor Anonymous()
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        return accessor;
    }
}
