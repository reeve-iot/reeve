using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Api.IntegrationTests.Plugins;

[Collection("IntegrationTests")]
public sealed class PluginReenableAfterStopTests(ReeveApiFactory factory)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SweepWait = TimeSpan.FromSeconds(75);

    [Fact]
    public async Task Enabling_a_stopped_instance_whose_row_is_enabled_starts_it_and_asks_its_sessions_for_a_snapshot()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("plugins-admin-reenable", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var client = factory.CreateClient();
        var manager = factory.Services.GetRequiredService<PluginInstanceManager>();
        var registry = factory.Services.GetRequiredService<IWorkloadSessionRegistry>();
        var resolver = factory.Services.GetRequiredService<IWorkloadDeviceIngestionResolver>();
        var sweep = factory.Services.GetServices<IHostedService>().OfType<PluginInstanceRecoveryHostedService>().Single();
        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Re-enable after stop", isEnabled: false);
        var workloadInstanceId = await SeedWorkloadInstanceAsync(instanceId);
        var session = new RecordingSession(workloadInstanceId);
        await registry.RegisterAsync(session);
        try
        {
            await EnableAsync(client, instanceId);
            await EventuallyAsync(() => manager.IsInstanceRunning(instanceId) && session.Closes >= 1);

            var passes = sweep.Passes;
            await EventuallyAsync(() => sweep.Passes > passes, SweepWait);
            passes = sweep.Passes;
            await manager.StopAllAsync(CancellationToken.None);
            manager.IsInstanceRunning(instanceId).Should().BeFalse();
            (await resolver.ResolveTargetAsync(workloadInstanceId)).Should().BeNull("a stopped owner takes no frames");

            await EnableAsync(client, instanceId);

            await EventuallyAsync(() => manager.IsInstanceRunning(instanceId) && session.Closes >= 2);
            sweep.Passes.Should().Be(passes, "the recovery sweep did not run, so the enable started the copy");
            var target = await resolver.ResolveTargetAsync(workloadInstanceId);
            target.Should().NotBeNull();
            target!.Value.ModuleInstanceId.Should().Be(instanceId);

            var before = CurrentRows();
            await EnableAsync(client, instanceId);
            await EventuallyAsync(() => !ReferenceEquals(CurrentRows(), before));
            await Task.Delay(TimeSpan.FromSeconds(1));
            await manager.SettledAsync(instanceId).WaitAsync(Bound);
            manager.IsInstanceRunning(instanceId).Should().BeTrue();
            session.Closes.Should().Be(2, "an enable of a running instance restarts nothing, so nothing was lost");
        }
        finally
        {
            await registry.RemoveAsync(workloadInstanceId, session.SessionId);
        }
    }

    private static async Task EnableAsync(HttpClient client, Guid instanceId)
    {
        var response = await client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(true));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<Guid> SeedWorkloadInstanceAsync(Guid pluginInstanceId)
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
        var instance = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, "zigbee2mqtt", "adapter", factory.Clock.UtcNow);
        await repository.AddAsync(instance);
        return instance.Id;
    }

    private static async Task EventuallyAsync(Func<bool> condition, TimeSpan? within = null)
    {
        using var bound = new CancellationTokenSource(within ?? Bound);
        while (!condition())
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound.Token);
    }

    private PluginInstanceState? CurrentRows() =>
        factory.Services.GetRequiredService<IClusterGenerations>().Current?.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType);

    private sealed class RecordingSession(Guid instanceId) : IWorkloadSessionHandle
    {
        public CancellationToken ClosingToken => CancellationToken.None;

        private int _closes;

        public Guid InstanceId { get; } = instanceId;
        public Guid SessionId { get; } = Guid.NewGuid();
        public WorkloadSessionInfo Info => new(
            InstanceId, SessionId, "spec-hash", new ProtocolRange("1", "1"), "1.0.0", null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        public int Closes => Volatile.Read(ref _closes);

        public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(true);

        public ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (envelope.Type == SessionFrameType.Close)
                Interlocked.Increment(ref _closes);
            return ValueTask.FromResult(true);
        }

        public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
