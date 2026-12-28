using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PooledInstancesAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string StartedBy = "started-by ";

    private static readonly IReadOnlyDictionary<string, string> EgressProxySettings = new Dictionary<string, string>
    {
        ["Plugins:Pools:EgressProxy:ListenAddress"] = "127.0.0.1",
        ["Plugins:Pools:EgressProxy:Port"] = "0",
        ["Plugins:Pools:EgressProxy:AdvertisedHost"] = "127.0.0.1",
    };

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
            var runningHere = await HealthAsync(rig.B.Services, instanceId);
            using var disabled = await rig.B.Client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(false));
            disabled.StatusCode.Should().Be(HttpStatusCode.OK, await disabled.Content.ReadAsStringAsync());
            await Waits.UntilAsync(
                async () => !PoolHostArrangement.ManagerOf(rig.C.Services).IsInstanceRunning(instanceId)
                    && (await HealthIfKnownAsync(rig.C.Services, instanceId))?.SupervisorState is null,
                "the other replica sees the instance stopped in its pool",
                PoolHostBounds.Registered);

            var stopped = await HealthIfKnownAsync(rig.C.Services, instanceId);

            running.Status.Should().NotBe("Unknown");
            running.SupervisorState.Should().Be("Running");
            runningHere.SupervisorState.Should().Be("Running");
            new[] { null, "Unknown" }.Should().Contain(stopped?.Status);
        });
    }

    [Fact]
    public async Task A_health_change_of_the_plugin_shows_on_another_replica_from_its_next_read_without_waiting_for_a_sweep()
    {
        await RunAsync("pooled-health", async (rig, instanceId, _) =>
        {
            var input = PoolHostArrangement.ManagerOf(rig.C.Services).GetInputPlugin(instanceId)!;
            await input.SendDeviceCommandAsync(PoolHostArrangement.DeviceSourceId, "set-health", "\"Degraded\"", CancellationToken.None);
            var manager = PoolHostArrangement.ManagerOf(rig.B.Services);
            var proxy = (GrainPooledInstance)rig.B.Services.GetRequiredService<PooledProxies>().Find(instanceId)!.Plugin;
            await proxy.HealthSettled.WaitAsync(PoolHostBounds.Rest);

            manager.GetHealth(instanceId);
            await proxy.HealthSettled.WaitAsync(PoolHostBounds.Rest);

            manager.GetHealth(instanceId).Status.Should().Be(PluginHealthStatus.Degraded);
        });
    }

    [Fact]
    public async Task A_replica_restarted_while_the_pool_keeps_running_leaves_the_instance_running_and_commands_and_host_calls_answer_from_both()
    {
        await RunAsync("pooled-restart", async (rig, instanceId, deviceId) =>
        {
            var before = PoolHostArrangement.RunningOf(rig.B.Services, instanceId)!.Incarnation;

            await rig.RestartCAsync();
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId);
            using var fromB = await rig.SendEchoAsync(rig.B, deviceId);
            using var fromC = await rig.SendEchoAsync(rig.C, deviceId);

            fromB.StatusCode.Should().Be(HttpStatusCode.OK, await fromB.Content.ReadAsStringAsync());
            fromC.StatusCode.Should().Be(HttpStatusCode.OK, await fromC.Content.ReadAsStringAsync());
            await WaitStoredAsync(rig.B, deviceId, "ping");
            PoolHostArrangement.RunningOf(rig.C.Services, instanceId)!.Incarnation.Should().Be(before);
        });
    }

    [Fact]
    public async Task An_instance_outlives_the_replica_that_started_it_and_works_on_through_the_other_and_a_state_reported_while_none_was_up_arrives_with_its_time()
    {
        await using var target = await LocalHttpTarget.StartAsync();
        await RunRigAsync("pooled-kill", ResolvingLocallyOnRealTime, EgressProxySettings, async rig =>
        {
            await rig.ServeOnlyFromBAndCAsync();
            var pool = await rig.CreatePoolAsync();
            await PoolHostArrangement.WaitPoolListsAsync(rig.B, pool, rig.B, rig.C);
            await rig.InstallWithEgressAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var gate = Path.Combine(Path.GetDirectoryName(rig.Probe.Path)!, "report.gate");
            var instanceId = await rig.CreateInstanceAsync(enabled: true, settings: new Dictionary<string, string>
            {
                ["http"] = target.UrlAt("example.org"),
                ["facade"] = "devices.report-when",
                ["report-gate"] = gate,
                ["report-device"] = PoolHostArrangement.DeviceSourceId,
            });
            var deviceId = await rig.SeedDeviceAsync(instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId);
            var (starter, survivor) = StarterOf(rig);
            var before = PoolHostArrangement.RunningOf(survivor.Services, instanceId)!.Incarnation;
            await FetchUntilAsync(rig, survivor, instanceId, "fetch 200");

            await rig.KillAsync(starter);
            using var echo = await rig.SendEchoAsync(survivor, deviceId);

            echo.StatusCode.Should().Be(HttpStatusCode.OK, await echo.Content.ReadAsStringAsync());
            await WaitStoredAsync(survivor, deviceId, "ping");
            await FetchUntilAsync(rig, survivor, instanceId, "fetch 200");

            await PoolHostArrangement.WaitPoolListsAsync(survivor, pool, survivor);
            await PoolHostArrangement.LeavePoolAsync(survivor, pool);
            await FetchUntilAsync(rig, survivor, instanceId, "fetch HttpRequestException");
            var opened = DateTimeOffset.UtcNow;
            await File.WriteAllTextAsync(gate, string.Empty);
            await rig.Probe.WaitForLineAsync("late-reported");
            var reported = DateTimeOffset.UtcNow;
            (await PoolHostArrangement.RawStateOfAsync(survivor.Services, deviceId)).Should().NotContain("late", "no replica could take the report");
            (await PoolHostArrangement.HeldRawStatesOfAsync(survivor.Services, deviceId))
                .Should().NotContain(state => state.Contains("late"), "no replica could take the report");
            await PoolHostArrangement.ReturnToPoolAsync(survivor);

            await WaitStoredAsync(survivor, deviceId, "late");
            await Waits.UntilAsync(
                async () => await PoolHostArrangement.RecordedAtOfAsync(survivor.Services, deviceId, "late") is not null,
                "the late state is in the history of the device",
                PoolHostBounds.Settled);
            (await PoolHostArrangement.RecordedAtOfAsync(survivor.Services, deviceId, "late")).Should()
                .BeOnOrAfter(opened.AddMilliseconds(-1)).And.BeOnOrBefore(reported, "the state keeps the time at which the plugin reported it");
            PoolHostArrangement.RunningOf(survivor.Services, instanceId)!.Incarnation.Should().Be(before, "nothing restarted the instance");
            rig.Probe.Lines().Count(line => line == "starting").Should().Be(1);
        });
    }

    [Fact]
    public async Task Deleting_an_instance_from_the_other_replica_lets_it_read_its_settings_and_secret_and_call_a_new_host_before_it_stops()
    {
        await using var target = await LocalHttpTarget.StartAsync();
        await RunRigAsync("pooled-removal", ResolvingLocallyOnRealTime, EgressProxySettings, async rig =>
        {
            await rig.ServeOnlyFromBAndCAsync();
            var pool = await rig.CreatePoolAsync();
            await PoolHostArrangement.WaitPoolListsAsync(rig.B, pool, rig.B, rig.C);
            await rig.InstallWithEgressAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: false);
            var config = new Dictionary<string, string>
            {
                ["probe"] = rig.Probe.Path,
                ["mode"] = "ok",
                ["token"] = "kept-secret",
                ["http"] = target.UrlAt("example.org"),
                ["instance-notice"] = "Also signs out at example.org.",
                ["instance-removing"] = "release",
                ["removal-instance"] = instanceId.ToString(),
            };
            using var update = await rig.B.Client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}", new UpdatePluginInstanceRequest("Pool fixture instance", true, config));
            update.StatusCode.Should().Be(HttpStatusCode.OK, await update.Content.ReadAsStringAsync());
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId);
            var (_, other) = StarterOf(rig);

            var notice = await other.Client.GetFromJsonAsync<PluginInstanceRemovalNoticeResponse>($"/api/plugins/instances/{instanceId}/removal-notice");
            using var delete = await rig.DeleteInstanceAsync(other, instanceId);

            notice.Should().Be(new PluginInstanceRemovalNoticeResponse("Also signs out at example.org.", PluginNotRunning: false));
            delete.StatusCode.Should().Be(HttpStatusCode.NoContent, await delete.Content.ReadAsStringAsync());
            await rig.Probe.WaitForLineAsync("disposed");
            rig.Probe.Lines().SkipWhile(line => line != "instance-removing").Where(line => line != "health").Should().Equal(
                "instance-removing", "stored-mode:ok", "stored-token:kept-secret", "fetch 200", "instance-released",
                "drain-capture", "stopping", "stopped", "disposed");
        });
    }

    [Fact]
    public async Task Nothing_brings_an_instance_back_while_its_plugin_releases_what_it_registered()
    {
        await RunRigAsync("pooled-removal-held", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var gate = Path.Combine(Path.GetDirectoryName(rig.Probe.Path)!, "removal.gate");
            var config = new Dictionary<string, string> { ["probe"] = rig.Probe.Path, ["instance-removing"] = "gate", ["removal-gate"] = gate };
            var instanceId = await rig.CreateInstanceAsync(enabled: true, settings: config);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId);

            var delete = rig.DeleteInstanceAsync(rig.B, instanceId);
            await rig.Probe.WaitForLineAsync("instance-removing");
            using var edit = await rig.C.Client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}", new UpdatePluginInstanceRequest("Edited", true, config));
            using var reload = await rig.ReloadAsync(rig.C, instanceId);
            using var disable = await rig.C.Client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(false));
            using var again = await rig.C.Client.DeleteAsync($"/api/plugins/instances/{instanceId}");
            await ChangeBuildAsync(rig.C, instanceId);
            var applied = await rig.C.Services.GetRequiredService<IPoolApplies>().ApplyAsync(pool.Id, CancellationToken.None);
            var beforeTheGate = rig.Probe.Lines();
            await File.WriteAllTextAsync(gate, string.Empty);
            using var deleted = await delete;

            new[] { edit, reload, disable, again }.Should().OnlyContain(answer => answer.StatusCode == HttpStatusCode.Conflict);
            applied.Should().BeOfType<PoolApplied.Observed>().Which.Observation.Instances.Single(instance => instance.InstanceId == instanceId)
                .State.Should().BeOfType<InstanceState.Running>("the new build does not reload the instance");
            beforeTheGate.Should().NotContain("stopping");
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
            await rig.Probe.WaitForLineAsync("disposed");
            rig.Probe.Lines().Count(line => line == "creating").Should().Be(1);
            rig.Probe.Lines().Count(line => line == "instance-removing").Should().Be(1);
        });
    }

    private static async Task ChangeBuildAsync(ReplicaHost at, Guid instanceId)
    {
        await using var scope = at.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstances.Where(row => row.Id == instanceId)
            .ExecuteUpdateAsync(row => row.SetProperty(entity => entity.ConfigRevision, entity => entity.ConfigRevision + 1));
    }

    [Fact]
    public async Task An_upload_in_progress_when_its_replica_is_killed_ends_with_an_error_and_leaves_nothing_stored_while_the_instance_runs_on()
    {
        await RunRigAsync("pooled-kill-upload", async rig =>
        {
            await rig.ServeOnlyFromBAndCAsync();
            var pool = await rig.CreatePoolAsync();
            await PoolHostArrangement.WaitPoolListsAsync(rig.B, pool, rig.B, rig.C);
            await rig.InstallAsync(PoolHostArrangement.RemoteTypeId);
            await rig.AssignAsync(rig.B, pool, PoolHostArrangement.RemoteTypeId);
            await rig.WaitAssignedEverywhereAsync(pool, PoolHostArrangement.RemoteTypeId);
            var gate = Path.Combine(Path.GetDirectoryName(rig.Probe.Path)!, "upload.gate");
            var key = $"half-written-{Guid.NewGuid():N}";
            var instanceId = await rig.CreateInstanceAsync(
                enabled: true,
                PoolHostArrangement.RemoteTypeId,
                new Dictionary<string, string> { ["facade"] = "storage.hold-upload", ["upload-key"] = key, ["upload-gate"] = gate });
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId);
            await rig.Probe.WaitForLineAsync("upload-held");
            var (holder, survivor) = StarterOf(rig);
            var before = PoolHostArrangement.RunningOf(survivor.Services, instanceId)!.Incarnation;

            await rig.KillAsync(holder);
            await File.WriteAllTextAsync(gate, string.Empty);
            await Waits.UntilAsync(
                () => rig.Probe.Lines().Any(line => line.StartsWith("upload-ended:", StringComparison.Ordinal)),
                "the upload ended once its source was released",
                PoolHostBounds.Settled);

            rig.Probe.Lines().Should().NotContain("upload-ended:committed");
            var storage = new ScopedObjectStorageAdapter(survivor.Services.GetRequiredService<IServiceScopeFactory>(), PoolHostArrangement.RemoteTypeId);
            (await storage.ExistsAsync(key, CancellationToken.None)).Should().BeFalse("an upload whose replica was killed stored nothing");
            await PoolHostArrangement.WaitPoolListsAsync(survivor, pool, survivor);
            PoolHostArrangement.RunningOf(survivor.Services, instanceId)!.Incarnation.Should().Be(before);
        });
    }

    [Fact]
    public async Task The_plugin_endpoint_answers_from_either_replica_for_an_instance_with_the_endpoint_grant_and_404_for_one_without()
    {
        await RunRigAsync("pooled-endpoint-grant", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync(PoolHostArrangement.RemoteTypeId);
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool, PoolHostArrangement.RemoteTypeId);
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool, PoolHostArrangement.RemoteTypeId);
            await rig.WaitAssignedEverywhereAsync(pool);
            var granted = await rig.CreateInstanceAsync(enabled: true, PoolHostArrangement.RemoteTypeId, new Dictionary<string, string> { ["http"] = "length" });
            var ungranted = await rig.CreateInstanceAsync(enabled: true);
            foreach (var replica in new[] { rig.B, rig.C })
            {
                await PoolHostArrangement.WaitRunningAsync(replica.Services, granted);
                await PoolHostArrangement.WaitRunningAsync(replica.Services, ungranted);
            }

            using var fromB = await rig.PostEndpointAsync(rig.B, PoolHostArrangement.RemoteTypeId, "abc");
            using var fromC = await rig.PostEndpointAsync(rig.C, PoolHostArrangement.RemoteTypeId, "abc");
            using var withoutGrantOnB = await rig.PostEndpointAsync(rig.B, PoolHostArrangement.PluginTypeId, "x");
            using var withoutGrantOnC = await rig.PostEndpointAsync(rig.C, PoolHostArrangement.PluginTypeId, "x");

            fromB.StatusCode.Should().Be(HttpStatusCode.OK, await fromB.Content.ReadAsStringAsync());
            (await fromB.Content.ReadAsStringAsync()).Should().Be("3");
            fromC.StatusCode.Should().Be(HttpStatusCode.OK, await fromC.Content.ReadAsStringAsync());
            withoutGrantOnB.StatusCode.Should().Be(HttpStatusCode.NotFound);
            withoutGrantOnC.StatusCode.Should().Be(HttpStatusCode.NotFound);
        });
    }

    [Fact]
    public async Task A_type_whose_build_the_pool_refuses_is_not_assigned_and_the_answer_carries_the_verification_text()
    {
        const string impostorTypeId = "pool-fixture-impostor";
        await RunRigAsync("pooled-refused-build", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync(impostorTypeId);

            using var response = await rig.TryAssignAsync(rig.B, pool, impostorTypeId);

            response.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().Contain("verification_refused").And.Contain(impostorTypeId);
        });
    }

    private static async Task<Reeve.Application.ReplicaStatus.PluginInstanceHealthStatus> HealthAsync(IServiceProvider host, Guid instanceId) =>
        (await host.GetRequiredService<IPluginFaultSnapshot>().HealthOfAsync([instanceId], CancellationToken.None)).Single();

    private static async Task<Reeve.Application.ReplicaStatus.PluginInstanceHealthStatus?> HealthIfKnownAsync(IServiceProvider host, Guid instanceId) =>
        (await host.GetRequiredService<IPluginFaultSnapshot>().HealthOfAsync([instanceId], CancellationToken.None)).SingleOrDefault();

    private static void ResolvingLocallyOnRealTime(IServiceCollection services)
    {
        services.AddSingleton<ISystemClock, SystemClock>();
        services.AddSingleton(sp => new SsrfGuard(
            sp.GetRequiredService<IOptions<SsrfGuardOptions>>(),
            sp.GetRequiredService<ILogger<SsrfGuard>>(),
            sp.GetRequiredService<IHostTlsTrust>(),
            sp.GetRequiredService<CertificateRejectionAlertReporter>(),
            allowlistProvider: sp.GetRequiredService<IEgressAllowlistProvider>())
        {
            ResolveHost = (_, _) => Task.FromResult(new[] { IPAddress.Loopback }),
        });
    }

    private static (ReplicaHost Starter, ReplicaHost Other) StarterOf(PoolHostArrangement rig)
    {
        var starter = rig.Probe.Lines().Single(line => line.StartsWith(StartedBy, StringComparison.Ordinal))[StartedBy.Length..];
        starter.Should().BeOneOf(rig.B.ReplicaId, rig.C.ReplicaId);
        return starter == rig.B.ReplicaId ? (rig.B, rig.C) : (rig.C, rig.B);
    }

    private static async Task FetchUntilAsync(PoolHostArrangement rig, ReplicaHost at, Guid instanceId, string outcome)
    {
        var input = PoolHostArrangement.ManagerOf(at.Services).GetInputPlugin(instanceId)!;
        await Waits.UntilAsync(
            async () =>
            {
                await input.SendDeviceCommandAsync(PoolHostArrangement.DeviceSourceId, "fetch", "{}", CancellationToken.None);
                return rig.Probe.Lines().LastOrDefault(line => line.StartsWith("fetch ", StringComparison.Ordinal)) == outcome;
            },
            $"the HTTP request of the plugin ends as '{outcome}'",
            PoolHostBounds.Settled);
    }

    private static Task WaitStoredAsync(ReplicaHost at, Guid deviceId, string part) =>
        Waits.UntilAsync(
            async () => (await PoolHostArrangement.RawStateOfAsync(at.Services, deviceId))?.Contains(part, StringComparison.Ordinal) == true,
            $"the state '{part}' the plugin reported through its host call is stored",
            PoolHostBounds.Settled);

    private Task RunRigAsync(string name, Func<PoolHostArrangement, Task> history) => RunRigAsync(name, null, null, history);

    private async Task RunRigAsync(
        string name, Action<IServiceCollection>? services, IReadOnlyDictionary<string, string>? settings, Func<PoolHostArrangement, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name, services, services, settings);
        Exception? failure = null;
        try
        {
            await history(rig);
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

    private async Task RunAsync(string name, Func<PoolHostArrangement, Guid, Guid, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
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
}
