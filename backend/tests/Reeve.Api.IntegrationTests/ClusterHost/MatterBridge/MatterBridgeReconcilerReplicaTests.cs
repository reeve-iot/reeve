using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Applications;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Api.IntegrationTests.ClusterHost.MatterBridge;

[Collection("IntegrationTests")]
public sealed class MatterBridgeReconcilerReplicaTests(ReeveApiFactory factory) : IDisposable
{
    private readonly HttpClient host = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Fact]
    public async Task A_device_exposure_set_on_the_host_is_in_the_replicas_state_when_acknowledged()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin", isEnabled: false);
        var lamp = await factory.CreateLogicalDeviceAsync("Light", "Lamp", null, plugin, "ext-1");
        await using var replica = await FencedReplica.StartServingAsync(factory);
        (await ReadAsync(replica, state => state.ExposedDevices.ContainsKey(lamp))).Should().BeFalse();

        (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{lamp}", new UpdateMatterBridgeDeviceExposureRequest(true)))
            .EnsureSuccessStatusCode();

        (await ReadAsync(replica, state => state.ExposedDevices.ContainsKey(lamp))).Should().BeTrue();
    }

    [Fact]
    public async Task An_exported_name_set_on_the_host_is_in_the_replicas_state_when_acknowledged()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin", isEnabled: false);
        var lamp = await factory.CreateLogicalDeviceAsync("Light", "Lamp", null, plugin, "ext-1");
        (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{lamp}", new UpdateMatterBridgeDeviceExposureRequest(true)))
            .EnsureSuccessStatusCode();
        await using var replica = await FencedReplica.StartServingAsync(factory);

        (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{lamp}/exported-name", new UpdateMatterBridgeDeviceNameRequest("Reading lamp")))
            .EnsureSuccessStatusCode();

        (await ReadAsync(replica, state => state.ExposedDevices[lamp].ExportedName)).Should().Be("Reading lamp");
    }

    [Fact]
    public async Task Bridge_options_saved_on_the_host_are_in_the_replicas_state_when_acknowledged()
    {
        await PrepareAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory);

        (await host.PutAsJsonAsync("api/integrations/matter-bridge",
            new UpdateMatterBridgeConfigRequest(false, "replica-instance", null, null, null, "Replica fabric", false, null)))
            .EnsureSuccessStatusCode();

        (await ReadAsync(replica, state => (state.Options.InstanceId, state.Options.FabricLabel)))
            .Should().Be(("replica-instance", "Replica fabric"));
    }

    [Fact]
    public async Task A_device_exposure_set_on_the_host_is_in_the_gate_of_the_link_on_another_replica()
    {
        await PrepareAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin", isEnabled: false);
        var lamp = await factory.CreateLogicalDeviceAsync("Light", "Lamp", null, plugin, "ext-1");
        await using var peer = await FencedReplica.StartServingAsync(factory);
        await SaveOptionsAsync("peer-instance", "Peer fabric");
        await ConnectBridgeAsync(peer.Services);
        var link = await LinkOfAsync(peer.Services, held => held.Options.InstanceId == "peer-instance");
        link.ExposedVisibleDevicesForTest.Should().NotContainKey(lamp);

        (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{lamp}", new UpdateMatterBridgeDeviceExposureRequest(true)))
            .EnsureSuccessStatusCode();

        await EventuallyAsync(() => link.ExposedVisibleDevicesForTest.ContainsKey(lamp));
    }

    [Fact]
    public async Task Bridge_options_changed_on_the_host_replace_the_link_on_another_replica()
    {
        await PrepareAsync();
        await using var peer = await FencedReplica.StartServingAsync(factory);
        await SaveOptionsAsync("first-instance", "First fabric");
        await ConnectBridgeAsync(peer.Services);
        var first = await LinkOfAsync(peer.Services, held => held.Options.InstanceId == "first-instance");

        await SaveOptionsAsync("second-instance", "Second fabric");

        var second = await LinkOfAsync(peer.Services, held => held.Options.InstanceId == "second-instance");
        second.Should().NotBeSameAs(first);
        second.Options.FabricLabel.Should().Be("Second fabric");
    }

    private async Task SaveOptionsAsync(string instanceId, string fabricLabel) =>
        (await host.PutAsJsonAsync("api/integrations/matter-bridge",
            new UpdateMatterBridgeConfigRequest(true, instanceId, TestAuthHandler.UserId, null, null, fabricLabel, false, null)))
            .EnsureSuccessStatusCode();

    private static async Task ConnectBridgeAsync(IServiceProvider replica)
    {
        using var scope = replica.CreateScope();
        var application = new WorkloadApplication(
            Guid.NewGuid(), MatterBridgeWellKnownIds.ApplicationTypeId, "Matter bridge",
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)), null, DateTimeOffset.UtcNow);
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.WorkloadApplications.Add(application);
        await db.SaveChangesAsync();
        var workload = WorkloadInstance.Create(
            Guid.NewGuid(), application.Id, MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, DateTimeOffset.UtcNow);
        await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>().AddAsync(workload);
        await replica.GetRequiredService<IWorkloadSessionRegistry>().RegisterAsync(new BridgeSession(workload.Id));
    }

    private sealed class BridgeSession(Guid workloadInstanceId) : IWorkloadSessionHandle
    {
        public CancellationToken ClosingToken => CancellationToken.None;
        public Guid InstanceId => workloadInstanceId;
        public Guid SessionId => Info.SessionId;
        public WorkloadSessionInfo Info { get; } = new(
            workloadInstanceId, Guid.NewGuid(), "spec-hash", new ProtocolRange("1", "1"), "1.0.0", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
        public ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
        public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private static async Task<MatterBridgeIntegrationHost.RunningLink> LinkOfAsync(
        IServiceProvider replica, Func<MatterBridgeIntegrationHost.RunningLink, bool> match)
    {
        var integrationHost = replica.GetRequiredService<MatterBridgeIntegrationHost>();
        MatterBridgeIntegrationHost.RunningLink? held = null;
        await EventuallyAsync(() => (held = integrationHost.LinkForTest) is { } running && match(running));
        return held!;
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(FencedReplica.Wait);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound.Token);
        }
    }

    private async Task PrepareAsync()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("admin-matter", SeedIds.AdministratorRoleId, true);
    }

    private static async Task<T> ReadAsync<T>(FencedReplica replica, Func<MatterBridgeState, T> read)
    {
        var runner = replica.Services.GetRequiredService<IConfigActionRunner>();
        var view = replica.Services.GetRequiredService<IConfigView<MatterBridgeState>>();
        T result = default!;
        var ran = await runner.TryRunAsync(_ =>
        {
            result = read(view.TryGet() ?? throw new InvalidOperationException("The replica holds no matter_bridge state."));
            return Task.CompletedTask;
        }, CancellationToken.None);
        ran.Should().BeTrue();
        return result;
    }
}
