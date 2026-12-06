using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.Hubs;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Cluster.AspNetCore;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class StalledReplicaFenceTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string Stalled = MediaPlaneReconciler.Type;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private readonly HttpClient host = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        factory.Clock.Reset();
        host.Dispose();
    }

    [Fact]
    public async Task A_replica_whose_reconciler_stalls_fences_after_its_allowance_gives_up_its_work_and_rejoins_once_the_fault_is_gone()
    {
        await factory.ResetDatabaseAsync();
        var (_, c) = await factory.PeersAsync();
        await AcceptanceSupport.AdministratorAsync(factory, "fence");
        var instance = await factory.CreatePluginInstanceAsync("virtual-devices", "Fence instance");
        await factory.PublishPluginInstanceAsync(instance);
        await Waits.UntilAsync(() => IsRunning(factory.Services, instance), "A starts the created instance");
        FencedReplica? stalled = null;
        HubConnection? hub = null;
        Exception? failure = null;
        try
        {
            stalled = await factory.StartReplicaAsync("fence");
            hub = new HubConnectionBuilder()
                .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options => options.UseTestServer(stalled.Server))
                .Build();
            await hub.StartAsync();
            var connections = stalled.Services.GetRequiredService<ClusterConnections>();
            await Waits.UntilAsync(() => connections.Count > 0, "the replica tracks the open hub connection");
            await AssertServingInitialWorkAsync(stalled, instance);

            var options = stalled.Services.GetRequiredService<IOptions<ClusterOptions>>().Value;
            var allowance = options.ReconcileTimeout!.Value + options.ApplyStallLimit;
            var attemptsBefore = FaultsFor(stalled).Attempts(Stalled);
            FaultsFor(stalled).Fail(Stalled);
            var (write, elapsed) = await AcceptanceSupport.TimedAsync(() => host.PutAsJsonAsync(
                "api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(false, true, false)));
            using (write)
            {
                await AcceptanceSupport.AssertAcknowledgedAsync(factory, write, elapsed);
            }

            ReplicaPhases.PhaseOf(stalled.Services).Should().NotBe(ReplicaPhase.Serving, "the acknowledgement counted the stalled replica out only once it fenced");
            elapsed.Should().BeGreaterThanOrEqualTo(allowance, "the replica fences only after its allowance, not at its first failure");
            FaultsFor(stalled).Attempts(Stalled).Should().BeGreaterThan(attemptsBefore, "the replica stopped serving because its reconciler failed");
            await ReplicaPhases.WaitForPhaseAsync(stalled.Services, ReplicaPhase.Fenced, Bound);
            Switches(c.Services).Should().Be(new StoredMediaPlaneSwitches(false, true, false, false), "the write the stalled replica could not apply is on the replica that could");
            await Waits.UntilAsync(() => connections.Count == 0, "fence step 4 aborts the connections that stay open");

            await AssertFencedAnswersAsync(stalled);
            await AssertInitialWorkReleasedAsync(stalled, instance);

            FaultsFor(stalled).Clear(Stalled);
            await ReplicaPhases.WaitForPhaseAsync(stalled.Services, ReplicaPhase.Serving, Bound + TimeSpan.FromSeconds(30));
            await Waits.UntilAsync(
                () => stalled.Services.GetRequiredService<ReplicaEligibility>().IsEligible, "the replica is readmitted to the work");
            await Waits.UntilAsync(() => Dispatchable(stalled.Services, instance), "dispatch resumes");
            Switches(stalled.Services).Should().Be(new StoredMediaPlaneSwitches(false, true, false, false), "the rejoin's full load applied the missed write");

            (write, elapsed) = await AcceptanceSupport.TimedAsync(() => host.PutAsJsonAsync(
                "api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(true, false, true)));
            using (write)
            {
                await AcceptanceSupport.AssertAcknowledgedAsync(factory, write, elapsed);
            }

            Switches(stalled.Services).Should().Be(new StoredMediaPlaneSwitches(true, false, true, false), "the rejoined replica is in the wait set again");
            Switches(c.Services).Should().Be(new StoredMediaPlaneSwitches(true, false, true, false));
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
                if (hub is not null)
                {
                    await hub.DisposeAsync();
                }

                if (stalled is not null)
                {
                    FaultsFor(stalled).ClearAll();
                    await factory.StopReplicaAsync(stalled);
                }
            }
            catch (Exception stopFailure) when (failure is not null)
            {
                throw new AggregateException("A replica did not stop after the test failed.", failure, stopFailure);
            }
            finally
            {
                await factory.RestoreFleetAsync(failure);
            }
        }
    }

    private static async Task AssertServingInitialWorkAsync(FencedReplica replica, Guid instance)
    {
        ReplicaPhases.PhaseOf(replica.Services).Should().Be(ReplicaPhase.Serving);
        await Waits.UntilAsync(
            () => replica.Services.GetRequiredService<ReplicaEligibility>().IsEligible, "the replica is eligible");
        await Waits.UntilAsync(() => IsRunning(replica.Services, instance), "the replica starts the created instance");
        Dispatchable(replica.Services, instance).Should().BeTrue("a serving replica dispatches to its running instance");
    }

    private static async Task AssertFencedAnswersAsync(FencedReplica replica)
    {
        ReplicaPhases.PhaseOf(replica.Services).Should().Be(ReplicaPhase.Fenced, "the backoff holds a replica whose epoch was short in Fenced");
        using var read = await replica.Client.GetAsync("/api/rooms");
        using var write = await replica.Client.PutAsJsonAsync("api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(true, true, true));
        foreach (var refused in new[] { read, write })
        {
            refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await AcceptanceSupport.ErrorCodeAsync(refused)).Should().Be("replica_fenced");
            refused.Headers.RetryAfter?.Delta.Should().BeGreaterThan(TimeSpan.Zero);
        }

        foreach (var exempt in new[] { "/health/live", "/version", "/api/client-config", "/api/auth/login-options", "/api/system/status", "/api/admin/recovery/status" })
        {
            using var answer = await replica.Client.GetAsync(exempt);
            answer.StatusCode.Should().NotBe(HttpStatusCode.ServiceUnavailable, $"{exempt} is on the exempt list");
            answer.StatusCode.Should().NotBe(HttpStatusCode.NotFound, $"{exempt} must still be a route: the fence refuses no request that reaches none");
        }

        ReplicaPhases.PhaseOf(replica.Services).Should().Be(ReplicaPhase.Fenced);
    }

    private static async Task AssertInitialWorkReleasedAsync(FencedReplica replica, Guid instance)
    {
        await Waits.UntilAsync(
            () => !replica.Services.GetRequiredService<ReplicaEligibility>().IsEligible, "eligibility turns off at the fence");
        IsRunning(replica.Services, instance).Should().BeTrue("a fence does not stop the instances");
        Dispatchable(replica.Services, instance).Should().BeFalse("a fenced replica dispatches nothing");
    }

    private static ReconcilerFaults FaultsFor(FencedReplica replica) => ClusterAcceptanceFactory.FaultsOf(replica.Services);

    private static StoredMediaPlaneSwitches Switches(IServiceProvider replica) =>
        PinnedRead.Read<StoredMediaPlaneSwitches, StoredMediaPlaneSwitches>(replica, Stalled, state => state);

    private static bool IsRunning(IServiceProvider services, Guid instance) =>
        services.GetRequiredService<IPluginInstanceManager>().IsInstanceRunning(instance);

    private static bool Dispatchable(IServiceProvider services, Guid instance) =>
        services.GetRequiredService<IPluginInstanceManager>().GetInputPlugin(instance) is not null;
}
