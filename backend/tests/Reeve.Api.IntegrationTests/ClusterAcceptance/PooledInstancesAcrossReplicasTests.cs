using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Protocol;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PooledInstancesAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task An_enabled_instance_of_a_pooled_type_runs_and_answers_a_device_command_from_either_replica()
    {
        await RunAsync("pooled-command", async (rig, instanceId, deviceId) =>
        {
            using var first = await rig.SendEchoAsync(rig.B, deviceId);
            using var second = await rig.SendEchoAsync(rig.C, deviceId);

            first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
            second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
            PoolHostArrangement.ManagerOf(rig.B.Services).IsInstanceRunning(instanceId).Should().BeTrue();
            PoolHostArrangement.ManagerOf(rig.C.Services).IsInstanceRunning(instanceId).Should().BeTrue();
        });
    }

    [Fact]
    public async Task The_reload_api_reloads_a_running_pooled_instance_from_either_replica_and_audits_each_reload_once()
    {
        await RunAsync("pooled-reload", async (rig, instanceId, _) =>
        {
            using var reload = await rig.ReloadAsync(rig.C, instanceId);

            reload.StatusCode.Should().Be(HttpStatusCode.OK, await reload.Content.ReadAsStringAsync());
            (await rig.AuditedReloadsAsync(instanceId)).Should().Equal("plugin.reload.completed", "plugin.reload.requested");
        });
    }

    [Fact]
    public async Task The_reload_api_answers_409_for_an_instance_that_is_disabled_and_404_for_one_that_does_not_exist()
    {
        await RunAsync("pooled-reload-refused", async (rig, instanceId, _) =>
        {
            using var disabled = await rig.B.Client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(false));
            disabled.StatusCode.Should().Be(HttpStatusCode.OK, await disabled.Content.ReadAsStringAsync());

            using var refused = await rig.ReloadAsync(rig.C, instanceId);
            using var missing = await rig.ReloadAsync(rig.C, Guid.NewGuid());

            refused.StatusCode.Should().Be(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        });
    }

    [Fact]
    public async Task The_status_of_a_replica_shows_the_state_the_supervisor_observed_for_the_instance()
    {
        await RunAsync("pooled-status", async (rig, instanceId, _) =>
        {
            var running = await HealthAsync(rig.C.Services, instanceId);
            using var disabled = await rig.B.Client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(false));
            disabled.StatusCode.Should().Be(HttpStatusCode.OK, await disabled.Content.ReadAsStringAsync());
            await Waits.UntilAsync(
                () => !PoolHostArrangement.ManagerOf(rig.C.Services).IsInstanceRunning(instanceId),
                "the other replica sees the instance stopped in its pool",
                PoolHostBounds.Registered);

            var stopped = await HealthAsync(rig.C.Services, instanceId);

            running.Status.Should().NotBe("Unknown");
            stopped.Status.Should().Be("Unknown");
        });
    }

    private static async Task<Reeve.Application.ReplicaStatus.PluginInstanceHealthStatus> HealthAsync(IServiceProvider host, Guid instanceId) =>
        (await host.GetRequiredService<IPluginFaultSnapshot>().HealthOfAsync([instanceId], CancellationToken.None)).Single();

    private async Task RunAsync(string name, Func<PoolHostArrangement, Guid, Guid, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
        Exception? failure = null;
        var pool = await rig.CreatePoolAsync();
        await using var silo = await StartSiloAsync(rig, pool);
        try
        {
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            var deviceId = await rig.SeedDeviceAsync(instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId);
            await history(rig, instanceId, deviceId);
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

    private static async Task<IAsyncDisposable> StartSiloAsync(PoolHostArrangement rig, PoolHostArrangement.HostedPool pool)
    {
        var exits = new List<int>();
        var backend = new PoolBackendClient(rig.B.Client, rig.B.Client.BaseAddress!, pool.Token, exits.Add);
        var identity = await PoolCertificateFetch.FetchAsync(backend, CancellationToken.None);
        var (siloPort, gatewayPort) = FreePorts();
        var endpoints = new PoolSiloEndpointSettings(siloPort, gatewayPort, System.Net.IPAddress.Loopback, null, null);
        var files = PoolFileDirectory.Resolve(pool.Id, Path.Combine(Path.GetTempPath(), "reeve-pooled-" + Guid.NewGuid().ToString("N")));
        files.Prepare();
        var plan = new PoolSiloPlan(identity, backend, endpoints, new PoolAdvertisementChoice.Advertised(System.Net.IPAddress.Loopback, siloPort, gatewayPort), PoolBuild.Current, files);
        return await PoolSilo.StartAsync(plan, new SilentLogs(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
    }

    private static (int Silo, int Gateway) FreePorts()
    {
        using var first = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        using var second = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        return (((System.Net.IPEndPoint)first.LocalEndpoint).Port, ((System.Net.IPEndPoint)second.LocalEndpoint).Port);
    }

    private sealed class SilentLogs : Microsoft.Extensions.Logging.ILoggerFactory
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
