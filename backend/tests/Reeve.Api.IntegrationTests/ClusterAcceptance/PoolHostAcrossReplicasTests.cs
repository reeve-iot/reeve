using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol;
using Microsoft.Extensions.DependencyInjection;

using SourceHealth = Reeve.Domain.Entities.SourceHealth;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolHostAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_pool_process_dialing_one_replica_is_admitted_there_and_another_replica_names_that_replica_as_the_host()
    {
        await RunAsync("pool-host-admission", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);

            await rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission);
            await Waits.UntilAsync(
                async () => (await rig.PoolOfAsync(rig.C, pool.Id)).HostReplicaId == rig.B.ReplicaId,
                $"the pool list of replica {rig.C.ReplicaId} names replica {rig.B.ReplicaId} as the host",
                PoolHostBounds.StatusView(rig.C.Services));

            var atC = await rig.PoolOfAsync(rig.C, pool.Id);
            atC.Connected.Should().BeTrue("the host's session counts as the pool's session on every replica");
            (await rig.PoolOfAsync(rig.B, pool.Id)).HostReplicaId.Should().Be(rig.B.ReplicaId);
            rig.C.Services.GetRequiredService<IPoolReplicas>().TryGetLocal(pool.Id).Should().BeNull("only the host holds the session");
        });
    }

    [Fact]
    public async Task A_second_process_dialing_another_replica_is_refused_as_hosted_elsewhere_while_the_first_lives()
    {
        await RunAsync("pool-host-refusal", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var first = rig.StartProcess(rig.BridgeB, pool);
            await rig.WaitAdmittedAsync(rig.B, first, pool, PoolHostBounds.Admission);
            var second = rig.StartProcess(rig.BridgeC, pool);

            await second.WaitForErrorAsync("pool_hosted_elsewhere", bound: PoolHostBounds.Admission);
            await second.WaitForErrorAsync("pool_hosted_elsewhere", count: 2, bound: PoolHostBounds.Admission);
            var refusedText = second.ErrorText;
            var stillRetrying = !second.HasExited;
            await second.DisposeAsync();

            refusedText.Contains(pool.Token, StringComparison.Ordinal).Should().BeFalse("the refused process writes no token");
            stillRetrying.Should().BeTrue("a refused pool keeps retrying");
            rig.C.Services.GetRequiredService<IPoolReplicas>().TryGetLocal(pool.Id).Should().BeNull();
            rig.B.Services.GetRequiredService<IPoolReplicas>().TryGetLocal(pool.Id).Should().NotBeNull();
            first.HasExited.Should().BeFalse("the refusal leaves the host's session alone");
        });
    }

    [Fact]
    public async Task An_instance_assigned_at_the_host_starts_there_and_the_other_replica_skips_it_and_forwards_a_device_command_to_the_host()
    {
        await RunAsync("pool-host-start", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            await Waits.UntilAsync(
                async () => (await rig.PoolOfAsync(rig.C, pool.Id)).HostReplicaId == rig.B.ReplicaId,
                $"the pool list of replica {rig.C.ReplicaId} names replica {rig.B.ReplicaId} as the host",
                PoolHostBounds.StatusView(rig.C.Services));

            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            var deviceId = await rig.SeedDeviceAsync(instanceId);

            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {process.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the pool process at the host");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            var answerAtC = await PoolHostArrangement.Within(
                PoolHostArrangement.ManagerOf(rig.C.Services).StartInstanceWithResultAsync(instanceId, CancellationToken.None),
                PoolHostBounds.PoolStart,
                "the other replica answers the start of the instance");
            await PoolHostArrangement.WaitRemoteAsync(rig.C.Services, instanceId);
            using var forwarded = await rig.SendEchoAsync(rig.C, deviceId);
            await Waits.UntilAsync(
                async () => (await PoolHostArrangement.RawStateOfAsync(rig.C.Services, deviceId))?.Contains("ping", StringComparison.Ordinal) == true,
                "the state change the instance at the host raised is visible at the other replica",
                PoolHostBounds.Settled);
            using var accepted = await rig.SendEchoAsync(rig.B, deviceId);

            answerAtC.Should().BeOfType<CallResult.NotStarted>().Which.Reason.Should().Be(NotStartedReason.NotPoolHost);
            PoolHostArrangement.ManagerOf(rig.C.Services).IsInstanceRunning(instanceId).Should().BeFalse("the instance does not run at the other replica");
            forwarded.StatusCode.Should().Be(HttpStatusCode.OK, await forwarded.Content.ReadAsStringAsync());
            accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        });
    }

    [Fact]
    public async Task A_type_assigned_at_a_replica_that_does_not_host_the_pool_is_verified_at_the_host_and_its_instance_starts_there()
    {
        await RunAsync("pool-host-assign-forward", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
            await Waits.UntilAsync(
                async () => (await rig.PoolOfAsync(rig.C, pool.Id)).HostReplicaId == rig.B.ReplicaId,
                $"the pool list of replica {rig.C.ReplicaId} names replica {rig.B.ReplicaId} as the host",
                PoolHostBounds.StatusView(rig.C.Services));

            await rig.AssignAsync(rig.C, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);

            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {process.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the pool process at the host");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            rig.C.Services.GetRequiredService<IPoolReplicas>().TryGetLocal(pool.Id).Should().BeNull("the replica that took the request holds no session of the pool");
            (await rig.AuditedAssignmentsAsync(PoolHostArrangement.PluginTypeId, pool.Id)).Should().Be(1, "the host wrote the assignment once");
        });
    }

    [Fact]
    public async Task An_instance_that_ran_in_the_launched_pool_on_both_replicas_runs_only_at_the_host_once_it_is_moved_into_the_pool()
    {
        await RunAsync("pool-host-move", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            await Task.WhenAll(new[] { rig.B.Services, rig.C.Services }.Select(host => Waits.UntilAsync(
                () => PoolHostArrangement.ManagerOf(host).IsInstanceRunning(instanceId)
                    && PoolHostArrangement.ManagerOf(host).GetInputPlugin(instanceId) is not null,
                "the instance runs in the launched pool of a replica",
                PoolHostBounds.PoolStart)));

            await rig.AssignAsync(rig.B, pool);

            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {process.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the pool process at the host");
            await Task.WhenAll(new[] { factory.Services, rig.C.Services }.Select(host => Waits.UntilAsync(
                () => !PoolHostArrangement.ManagerOf(host).IsInstanceRunning(instanceId),
                "the instance stops at a replica that does not host the pool",
                PoolHostBounds.PoolStart)));

            await Waits.UntilAsync(
                async () => (await rig.PoolOfAsync(rig.B, pool.Id)).Types!
                    .SingleOrDefault(type => type.PluginTypeId == PoolHostArrangement.PluginTypeId)?.Instances
                    .SingleOrDefault(instance => instance.InstanceId == instanceId)?.RunningPoolId == pool.Id,
                "the host reports the instance as running in the pool",
                PoolHostBounds.Settled);
            var answerAtC = await PoolHostArrangement.Within(
                PoolHostArrangement.ManagerOf(rig.C.Services).StartInstanceWithResultAsync(instanceId, CancellationToken.None),
                PoolHostBounds.PoolStart,
                "the other replica answers the start of the instance");
            answerAtC.Should().BeOfType<CallResult.NotStarted>().Which.Reason.Should().Be(NotStartedReason.NotPoolHost);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRemoteAsync(rig.C.Services, instanceId);
        });
    }

    [Fact]
    public async Task A_killed_pool_process_at_a_live_host_is_an_outage_until_a_new_process_at_the_other_replica_starts_the_instance()
    {
        await RunAsync("pool-host-kill", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var first = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, first, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            var deviceId = await rig.SeedDeviceAsync(instanceId);
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {first.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the pool process at the host");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);

            await first.DisposeAsync();

            await Waits.UntilAsync(
                async () => await rig.SourceOfAsync(deviceId) is { Health: SourceHealth.Offline, OfflineByHost: true, Availability: DeviceAvailability.Offline },
                "the loss of the pool is recorded as an outage on the source of the instance",
                PoolHostBounds.PoolLossRecorded(rig.B.Services));
            var second = rig.StartProcess(rig.BridgeC, pool);
            await rig.WaitAdmittedAsync(rig.C, second, pool, PoolHostBounds.AdmissionAfterLoss(rig.C.Services));

            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {second.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the new pool process");
            await Waits.UntilAsync(
                async () => await rig.SourceOfAsync(deviceId) is { Health: SourceHealth.Online, OfflineByHost: false, Availability: DeviceAvailability.Online },
                "the start at the new host lifts the outage",
                PoolHostBounds.Settled);
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId);
            using var local = await rig.SendEchoAsync(rig.C, deviceId);
            await PoolHostArrangement.WaitRemoteAsync(rig.B.Services, instanceId);
            using var forwarded = await rig.SendEchoAsync(rig.B, deviceId);

            local.StatusCode.Should().Be(HttpStatusCode.OK, await local.Content.ReadAsStringAsync());
            forwarded.StatusCode.Should().Be(HttpStatusCode.OK, await forwarded.Content.ReadAsStringAsync());
        });
    }

    [Fact]
    public async Task A_host_that_stops_ends_its_pool_process_with_zero_and_a_new_process_at_the_other_replica_starts_the_instance()
    {
        await RunAsync("pool-host-stop", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var first = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, first, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            var deviceId = await rig.SeedDeviceAsync(instanceId);
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {first.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the pool process at the host");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);

            await PoolHostArrangement.Within(rig.StopAsync(rig.B), PoolHostBounds.HostStop, "the host stops");

            (await PoolHostArrangement.Within(first.ExitCodeAsync(), PoolDeadlines.SessionEndExit, "the pool process of the stopped host ends")).Should().Be(0);
            first.ErrorText.Should().Contain($"asked the pool {pool.Id} to shut down");
            await AssertNoOutageAsync(rig, deviceId);
            var second = rig.StartProcess(rig.BridgeC, pool);
            var admitted = rig.WaitAdmittedAsync(rig.C, second, pool, PoolHostBounds.AdmissionAfterStop(rig.C.Services));
            await Waits.UntilAsync(
                async () =>
                {
                    await AssertNoOutageAsync(rig, deviceId);
                    return admitted.IsCompleted;
                },
                "the new process is admitted at the other replica while no outage is recorded",
                PoolHostBounds.AdmissionAfterStop(rig.C.Services));
            await admitted;
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {second.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the new pool process");
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId, () => AssertNoOutageAsync(rig, deviceId));
            await Waits.UntilAsync(
                async () => await rig.SourceOfAsync(deviceId) is { Health: SourceHealth.Online, OfflineByHost: false, Availability: DeviceAvailability.Online },
                "the source of the instance is online once the new host runs it",
                PoolHostBounds.Settled);
            using var local = await rig.SendEchoAsync(rig.C, deviceId);
            local.StatusCode.Should().Be(HttpStatusCode.OK, await local.Content.ReadAsStringAsync());
        });
    }

    [Fact]
    public async Task The_other_replica_forwards_the_plugin_endpoint_a_view_and_a_test_notification_to_the_host_and_answers_404_for_an_instance_without_the_endpoint_grant()
    {
        await RunAsync("pool-host-forward", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(PoolHostArrangement.RemoteTypeId), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool, PoolHostArrangement.RemoteTypeId);
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool, PoolHostArrangement.RemoteTypeId);
            await rig.WaitAssignedEverywhereAsync(pool);
            var remoteInstance = await rig.CreateInstanceAsync(enabled: true, PoolHostArrangement.RemoteTypeId, new Dictionary<string, string> { ["http"] = "length" });
            var plainInstance = await rig.CreateInstanceAsync(enabled: true);
            await Task.WhenAll(
                PoolHostArrangement.WaitRunningAsync(rig.B.Services, remoteInstance),
                PoolHostArrangement.WaitRunningAsync(rig.B.Services, plainInstance));
            await Task.WhenAll(
                PoolHostArrangement.WaitRemoteAsync(rig.C.Services, remoteInstance),
                PoolHostArrangement.WaitRemoteAsync(rig.C.Services, plainInstance));
            var limit = PoolPayloadLimits.MaxEndpointBodyBytes;

            using var fits = await rig.PostEndpointAsync(rig.C, PoolHostArrangement.RemoteTypeId, new string('a', limit));
            using var over = await rig.PostEndpointAsync(rig.C, PoolHostArrangement.RemoteTypeId, new string('a', limit + 1));
            using var withoutGrant = await rig.PostEndpointAsync(rig.C, PoolHostArrangement.PluginTypeId, "x");
            using var view = await rig.GetViewAsync(rig.C, remoteInstance);
            using var notification = await rig.TestNotificationAsync(rig.C, remoteInstance);

            fits.StatusCode.Should().Be(HttpStatusCode.OK, await fits.Content.ReadAsStringAsync());
            (await fits.Content.ReadAsStringAsync()).Should().Be(limit.ToString(System.Globalization.CultureInfo.InvariantCulture), "the plugin received the whole body");
            over.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, "a body over the pool limit is refused before any forward");
            withoutGrant.StatusCode.Should().Be(HttpStatusCode.NotFound, "an instance without the endpoint grant has no endpoint at the other replica");
            view.StatusCode.Should().Be(HttpStatusCode.OK, await view.Content.ReadAsStringAsync());
            notification.StatusCode.Should().Be(HttpStatusCode.OK, await notification.Content.ReadAsStringAsync());
            (await notification.Content.ReadAsStringAsync()).Should().Contain("fixture", "the sink at the host delivered the test notification");
        });
    }

    [Fact]
    public async Task A_reload_requested_at_the_other_replica_reloads_the_instance_at_the_host_and_is_answered_with_the_response_of_the_host()
    {
        await RunAsync("pool-host-reload", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {process.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the pool process at the host");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRemoteAsync(rig.C.Services, instanceId);

            using var reload = await rig.ReloadAsync(rig.C, instanceId);

            reload.StatusCode.Should().Be(HttpStatusCode.OK, await reload.Content.ReadAsStringAsync());
            using var body = JsonDocument.Parse(await reload.Content.ReadAsStringAsync());
            body.RootElement.GetProperty("replicaId").GetString().Should().Be(rig.B.ReplicaId, "the response is the response of the host");
            body.RootElement.GetProperty("instanceId").GetGuid().Should().Be(instanceId);
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {process.ProcessId}", count: 2), PoolHostBounds.PoolStart, "the instance starts again in the pool process at the host");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            (await rig.AuditedReloadsAsync(instanceId)).Should().Equal(["plugin.reload.completed", "plugin.reload.requested"], "the host wrote the audits once");
        });
    }

    [Fact]
    public async Task A_pool_process_replaced_at_the_host_gives_the_other_replica_working_calls_again()
    {
        await RunAsync("pool-host-replace", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var first = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, first, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            var deviceId = await rig.SeedDeviceAsync(instanceId);
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {first.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the pool process at the host");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRemoteAsync(rig.C.Services, instanceId);
            using var before = await rig.SendEchoAsync(rig.C, deviceId);
            before.StatusCode.Should().Be(HttpStatusCode.OK, await before.Content.ReadAsStringAsync());

            await first.DisposeAsync();
            await Waits.UntilAsync(
                async () => await rig.SourceOfAsync(deviceId) is { Health: SourceHealth.Offline, OfflineByHost: true, Availability: DeviceAvailability.Offline },
                "the loss of the pool is recorded as an outage on the source of the instance",
                PoolHostBounds.PoolLossRecorded(rig.B.Services));
            var second = rig.StartProcess(rig.BridgeB, pool);
            await rig.WaitAdmittedAsync(rig.B, second, pool, PoolHostBounds.AdmissionAfterLoss(rig.B.Services));
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {second.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the new pool process");
            await Waits.UntilAsync(
                async () => await rig.SourceOfAsync(deviceId) is { Health: SourceHealth.Online, OfflineByHost: false, Availability: DeviceAvailability.Online },
                "the start in the new pool process lifts the outage",
                PoolHostBounds.Settled);

            await Waits.UntilAsync(
                async () =>
                {
                    using var again = await rig.SendEchoAsync(rig.C, deviceId);
                    return again.StatusCode == HttpStatusCode.OK;
                },
                "a device command at the other replica reaches the instance in the new pool process",
                PoolHostBounds.StatusView(rig.C.Services));
        });
    }

    [Fact]
    public async Task A_token_rotated_at_one_replica_closes_the_session_at_the_host()
    {
        await RunAsync("pool-host-rotate", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission);

            using var rotation = await PoolHostArrangement.Within(
                rig.C.Client.PostAsync($"/api/plugins/pools/{pool.Id}/token", null),
                PoolHostBounds.Rest,
                "the token is rotated");

            rotation.StatusCode.Should().Be(HttpStatusCode.OK, await rotation.Content.ReadAsStringAsync());
            await process.WaitForErrorAsync($"shut down: {PluginPoolService.TokenRotatedCloseReason}", bound: PoolHostBounds.Convergence);
            (await PoolHostArrangement.Within(process.ExitCodeAsync(), PoolDeadlines.SessionEndExit, "the pool process whose token was rotated ends")).Should().Be(0);
        });
    }

    [Fact]
    public async Task An_open_at_the_other_replica_for_a_camera_of_the_instance_at_the_host_relays_the_signal_of_the_plugin_and_the_loss_of_the_pool_ends_the_session_with_an_end()
    {
        await RunAsync("pool-host-webrtc", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(PoolHostArrangement.RemoteTypeId), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool, PoolHostArrangement.RemoteTypeId);
            await rig.WaitAssignedEverywhereAsync(pool, PoolHostArrangement.RemoteTypeId);
            var instanceId = await rig.CreateInstanceAsync(
                enabled: true,
                PoolHostArrangement.RemoteTypeId,
                new Dictionary<string, string> { ["webrtc"] = "open", ["webrtc-can"] = "true" });
            var deviceId = await rig.SeedCameraAsync(instanceId, "inside");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRemoteAsync(rig.C.Services, instanceId);
            var bound = PoolHostBounds.Rest;

            using var socket = await PoolHostArrangement.Within(PoolHostViewerSocket.ConnectAsync(rig.C, deviceId, bound), bound, "the signalling socket at the other replica opens");
            var announced = await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the socket announces the ice servers");
            var fromPlugin = await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the signal the plugin raised while it opened reaches the socket");
            await socket.SendAsync("""{"type":"offer","sdp":"v=0 from the viewer"}""", bound);
            var answer = await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the answer of the plugin to the viewer message reaches the socket");
            await PoolHostArrangement.Within(process.DisposeAsync().AsTask(), PoolHostBounds.Rest, "the pool process at the host is killed");
            var ended = await PoolHostArrangement.Within(socket.ReadAsync(PoolHostBounds.PoolLossRecorded(rig.B.Services)), PoolHostBounds.PoolLossRecorded(rig.B.Services), "the loss of the pool ends the session at the other replica");

            announced.GetProperty("type").GetString().Should().Be("ice-servers");
            fromPlugin.GetProperty("type").GetString().Should().Be("candidate", "the plugin at the host raised its candidate through the callback");
            answer.GetProperty("type").GetString().Should().Be("answer");
            answer.GetProperty("sdp").GetString().Should().Be("fixture-answer");
            rig.Probe.Lines().Should().Contain(line => line.StartsWith("webrtc-signal:inside:Offer|", StringComparison.Ordinal), "the viewer message reached the plugin at the host");
            ended.GetProperty("type").GetString().Should().Be("end");
        });
    }

    private static async Task AssertNoOutageAsync(PoolHostArrangement rig, Guid deviceId) =>
        (await rig.SourceOfAsync(deviceId)).OfflineByHost.Should().BeFalse("a graceful stop of the host records no outage");

    private async Task RunAsync(string name, Func<PoolHostArrangement, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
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
}
