using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Api.IntegrationTests.Fixtures;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions.Cameras;

using SourceHealth = Reeve.Domain.Entities.SourceHealth;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class FailedStartOutageTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string CameraType = "fake-camera";

    private const string MarkerType = "fake-camera-marker";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_clustered_replicas_failed_start_leaves_the_sources_of_an_instance_a_peer_serves_online()
    {
        await RunAsync("failed-start-clustered", clustered: true, async arrangement =>
        {
            await Waits.UntilAsync(() => arrangement.Barrier.Faulted.IsCompleted, "the replica's start of the camera instance faults");
            await Waits.UntilAsync(
                async () => (await SourceOfAsync(arrangement.Marker)).Health == SourceHealth.Online,
                "the replica's recorder has handled the camera's fault and then the marker's start");

            var camera = await SourceOfAsync(arrangement.Instance);
            camera.Health.Should().Be(SourceHealth.Online, "a peer serves the instance, so one replica's failed start is no outage");
            camera.OfflineByHost.Should().BeFalse();
            using var snapshot = await arrangement.OnA.GetAsync($"api/devices/{arrangement.Camera}/camera/snapshot");
            snapshot.StatusCode.Should().Be(HttpStatusCode.OK, "the replica serving the camera still answers for it");
        });
    }

    [Fact]
    public async Task Unclustered_replicas_that_share_a_database_record_one_replicas_failed_start_as_an_outage_for_all()
    {
        await RunAsync("failed-start-unclustered", clustered: false, async arrangement =>
        {
            await Waits.UntilAsync(() => arrangement.Barrier.Faulted.IsCompleted, "the replica's start of the camera instance faults");
            await Waits.UntilAsync(
                async () => await SourceOfAsync(arrangement.Instance) is { Health: SourceHealth.Offline, OfflineByHost: true },
                "the unclustered replica records the camera's source Offline");

            using var snapshot = await arrangement.OnA.GetAsync($"api/devices/{arrangement.Camera}/camera/snapshot");
            snapshot.StatusCode.Should().Be(HttpStatusCode.NotFound, "the Offline source is read by every replica");
        });
    }

    private async Task RunAsync(string name, bool clustered, Func<Arrangement, Task> history)
    {
        await factory.ResetDatabaseAsync();
        await factory.AssertAllServingAsync(Waits.Deferred);
        await factory.PeersAsync();
        await AcceptanceSupport.AdministratorAsync(factory, name);
        await using var workload = await FakeCameraWorkload.StartAsync();
        using var onA = factory.CreateClient();
        var manager = factory.Services.GetRequiredService<PluginInstanceManager>();
        var skipping = factory.Hosts.ToList();
        Guid? instanceId = null;
        FencedReplica? b = null;
        Exception? failure = null;
        try
        {
            foreach (var host in skipping)
            {
                host.GetRequiredService<PluginRegistry>().MarkInstanceless(CameraType);
            }

            instanceId = await factory.CreatePluginInstanceAsync(CameraType, "Fake Camera");
            var cameraId = await factory.CreateLogicalDeviceAsync("Camera", "Front Door", null, instanceId.Value, "camera-1");
            await factory.RegisterTestPluginAsync(
                factory.Services,
                instanceId.Value,
                new FakeCameraPlugin { Origin = new CameraMediaOrigin(workload.BaseUri, "/api/frame.jpeg", "/api/stream.mp4") },
                CameraType);

            var marker = await factory.CreatePluginInstanceAsync(MarkerType, "Marker", isEnabled: false);
            await factory.CreateLogicalDeviceAsync("Camera", "Marker", null, marker, "marker-1");
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DeviceSources
                    .Where(source => source.PluginInstanceId == marker)
                    .ExecuteUpdateAsync(set => set.SetProperty(source => source.Health, SourceHealth.Offline).SetProperty(source => source.OfflineByHost, true));
            }

            var settings = new Dictionary<string, string> { ["Coordination:Clustered"] = clustered ? "true" : "false" };
            b = await factory.StartReplicaAsync(
                "failed-start-b",
                services => services.AddSingleton<IHostedService>(provider => new FaultBarrier(
                    provider.GetRequiredService<PluginRuntimeRecords>(), instanceId.Value, marker)),
                settings);
            await history(new Arrangement(instanceId.Value, cameraId, marker, onA, b.Services.GetServices<IHostedService>().OfType<FaultBarrier>().Single()));
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
                if (b is not null)
                {
                    await factory.StopReplicaAsync(b);
                }
            }
            finally
            {
                if (instanceId is { } id)
                {
                    manager.UnregisterTestPlugin(id);
                    await DisableAsync(id);
                }

                foreach (var host in skipping)
                {
                    host.GetRequiredService<PluginRegistry>().ClearInstanceless(CameraType);
                }

                await factory.RestoreFleetAsync(failure);
            }
        }
    }

    private async Task DisableAsync(Guid instanceId)
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = await db.PluginInstances.SingleAsync(item => item.Id == instanceId);
            row.SetEnabled(false, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }

        await factory.PublishPluginInstanceAsync(instanceId);
    }

    private async Task<(SourceHealth Health, bool OfflineByHost)> SourceOfAsync(Guid instanceId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var source = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DeviceSources.AsNoTracking()
            .Where(item => item.PluginInstanceId == instanceId)
            .Select(item => new { item.Health, item.OfflineByHost })
            .SingleAsync();
        return (source.Health, source.OfflineByHost);
    }

    private sealed record Arrangement(Guid Instance, Guid Camera, Guid Marker, HttpClient OnA, FaultBarrier Barrier);

    private sealed class FaultBarrier : IHostedService
    {
        private readonly TaskCompletionSource faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly PluginRuntimeRecords records;
        private readonly Guid camera;
        private readonly Guid marker;

        public FaultBarrier(PluginRuntimeRecords records, Guid camera, Guid marker)
        {
            (this.records, this.camera, this.marker) = (records, camera, marker);
            records.InstanceStatusChanged += OnChanged;
        }

        public Task Faulted => faulted.Task;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            records.InstanceStatusChanged -= OnChanged;
            return Task.CompletedTask;
        }

        private void OnChanged(InstanceRecord record)
        {
            if (record.InstanceId != camera || record.Status != InstanceStatus.Faulted)
            {
                return;
            }

            records.SetFinal(marker, MarkerType, null, InstanceStatus.Running);
            faulted.TrySetResult();
        }
    }
}
