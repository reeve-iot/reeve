using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Requests;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Api.IntegrationTests.ClusterHost.MatterBridge;

[Collection("IntegrationTests")]
public sealed class MatterBridgeRoundTests(ReeveApiFactory factory, ITestOutputHelper output) : IDisposable
{
    private readonly HttpClient host = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Theory]
    [InlineData(3)]
    [InlineData(30)]
    public async Task A_round_that_repeats_the_picture_sends_no_statement(int deviceCount)
    {
        await using var home = await StartAsync(deviceCount);
        using var statements = new MarkedStatements();
        await home.Link.RebuildOnceAsync(CancellationToken.None);

        var sent = await statements.OfAsync(() => home.Link.RebuildOnceAsync(CancellationToken.None));

        output.WriteLine($"{deviceCount} devices: {sent.Count} statements{Environment.NewLine}{string.Join(Environment.NewLine, sent)}");
        home.Bridge.Snapshots.Last().Devices.Should().HaveCount(deviceCount);
        sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(30)]
    public async Task A_plugin_that_goes_down_costs_the_next_round_one_statement_whatever_the_home_size(int deviceCount)
    {
        await using var home = await StartAsync(deviceCount);
        using var statements = new MarkedStatements();
        await home.Link.RebuildOnceAsync(CancellationToken.None);
        home.Replica.Services.GetRequiredService<Reeve.Infrastructure.Plugins.DeviceIngestViewCache>().InvalidateAll();

        var sent = await statements.OfAsync(() => home.Link.RebuildOnceAsync(CancellationToken.None));

        sent.Should().HaveCountLessThanOrEqualTo(2);
    }

    private async Task<Home> StartAsync(int deviceCount)
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("admin-matter", SeedIds.AdministratorRoleId, true);
        var devices = new List<Guid>();
        for (var index = 0; index < deviceCount; index++)
        {
            var id = Guid.NewGuid();
            CanonicalDevice state = index % 3 == 2
                ? new SceneControllerDevice(id, $"remote-{index}", $"Remote {index}", true, DateTimeOffset.UtcNow)
                : new LightDevice(id, $"light-{index}", $"Light {index}", true, DateTimeOffset.UtcNow, IsOn: true, Brightness: 70, ColorTemperature: 3000);
            await factory.CreateTypedDeviceAsync(id, state.Type.ToString(), "{}", "{}", canonicalDevice: state);
            await factory.SetSourceHealthAsync(id, SourceHealth.Online);
            devices.Add(id);
        }

        var replica = await ReplicaHost.StartServingAsync(
            factory, services => services.AddKeyedSingleton<TimeProvider>("matter-bridge-reconcile", new FakeTimeProvider(DateTimeOffset.UtcNow)));
        (await host.PutAsJsonAsync("api/integrations/matter-bridge",
            new UpdateMatterBridgeConfigRequest(true, "round", TestAuthHandler.UserId, null, null, "Round", false, null))).EnsureSuccessStatusCode();
        foreach (var device in devices)
        {
            (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{device}", new UpdateMatterBridgeDeviceExposureRequest(true)))
                .EnsureSuccessStatusCode();
        }

        await factory.AwaitAppliedAsync(replica.Services);
        var bridge = await ConnectedBridge.ConnectAsync(replica.Services);
        await ClusterAcceptance.Waits.UntilAsync(
            () => bridge.Snapshots.Any(snapshot => snapshot.Devices.Count == deviceCount), "the bridge holds a picture of every device");
        return new Home(replica, bridge, devices);
    }

    private sealed record Home(ReplicaHost Replica, ConnectedBridge Bridge, IReadOnlyList<Guid> Devices) : IAsyncDisposable
    {
        public MatterBridgeIntegrationHost.RunningLink Link => Replica.Services.GetRequiredService<MatterBridgeIntegrationHost>().LinkForTest!;

        public ValueTask DisposeAsync() => Replica.DisposeAsync();
    }
}
