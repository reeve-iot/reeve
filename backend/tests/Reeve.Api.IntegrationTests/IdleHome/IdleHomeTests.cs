using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Api.IntegrationTests.ClusterHost.MatterBridge;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Api.IntegrationTests.IdleHome;

[Collection("IdleHome")]
public sealed class IdleHomeTests(IdleHomeFactory factory, ITestOutputHelper output) : IDisposable
{
    private static readonly TimeSpan Settling = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan Counted = TimeSpan.FromMinutes(3);

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_home_where_nothing_happens_sends_only_the_statements_that_are_known_to_be_needed()
    {
        var rig = await PoolHostArrangement.StartAsync(factory, "idle-home", AsInProduction, AsInProduction);
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            await rig.AddSiloAsync(pool);
            await rig.AddSiloAsync(await rig.RotateAsync(new PoolHostArrangement.HostedPool(PoolIds.Default, string.Empty)));
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            var bridge = await ExposeOverMatterAsync(rig, await rig.SeedDeviceAsync(instanceId));

            await using var counts = new StatementCounts(factory.PostgresConnectionString);
            await AliveForAsync(counts, rig.B.ReplicaId, Settling);
            await counts.StartAsync();
            var before = bridge.Snapshots.Count;
            await AliveForAsync(counts, rig.B.ReplicaId, Counted);

            var statements = await counts.ReadAsync();
            foreach (var statement in statements)
            {
                output.WriteLine($"{statement.Calls,6} {statement.Text}");
            }

            bridge.Snapshots.Count.Should().BeGreaterThan(before + 1, "the bridge is sent the whole picture again and again while nothing happens");
            IdleStatements.Unexpected(statements).Should().BeEmpty(
                "an idle home sends only what IdleStatements lists; a new poll needs an entry there that says why it cannot wait for an event");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await rig.FinishAsync(failure);
        }
    }

    private async Task<ConnectedBridge> ExposeOverMatterAsync(PoolHostArrangement rig, Guid pooledDevice)
    {
        var button = Guid.NewGuid();
        await factory.CreateTypedDeviceAsync(button, nameof(DeviceType.SceneController), "{}", "{}");
        Guid[] devices = [pooledDevice, button];
        using var client = factory.CreateClient();
        (await client.PutAsJsonAsync("api/integrations/matter-bridge",
            new UpdateMatterBridgeConfigRequest(true, "idle", TestAuthHandler.UserId, null, null, "Idle", false, null))).EnsureSuccessStatusCode();
        foreach (var device in devices)
        {
            (await client.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{device}", new UpdateMatterBridgeDeviceExposureRequest(true)))
                .EnsureSuccessStatusCode();
        }

        await factory.AwaitAppliedAsync(rig.B.Services);
        var bridge = await ConnectedBridge.ConnectAsync(rig.B.Services);
        await Waits.UntilAsync(
            () => bridge.Snapshots.Any(snapshot => snapshot.Devices.Count == devices.Length), "the bridge holds a picture of every device");
        return bridge;
    }

    private static void AsInProduction(IServiceCollection services) => services.AddSingleton(PoolClientSettings.Default);

    private static async Task AliveForAsync(StatementCounts counts, string siloName, TimeSpan time)
    {
        var first = await counts.LastBeatAsync(siloName);
        await Waits.UntilAsync(
            async () => await counts.LastBeatAsync(siloName) - first >= time,
            $"the replica has written its alive time for {time}",
            2 * time);
    }
}
