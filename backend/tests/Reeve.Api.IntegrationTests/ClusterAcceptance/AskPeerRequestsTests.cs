using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "Ask")]
public sealed class AskPeerRequestsTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AnswerBound = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan LeaseBound = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReadmissionBound = TimeSpan.FromMinutes(3);

    private readonly HttpClient onA = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        onA.Dispose();
    }

    [Fact]
    public async Task a_matter_verb_on_a_non_holder_runs_on_the_holder_is_unconfirmed_when_the_holder_dies_and_busy_until_its_lease_ends()
    {
        var (b, admin) = await PrepareAsync("ask-matter");
        FencedReplica? holder = null;
        Exception? failure = null;
        try
        {
            holder = await factory.StartReplicaAsync("ask-matter", FakeMatterBridgeSession.Install, linkRedis: true);
            var bridge = FakeMatterBridgeSession.Of(holder.Services);
            await TakeTheLinkOnAsync(holder);
            (await onA.PutAsJsonAsync("api/integrations/matter-bridge",
                new UpdateMatterBridgeConfigRequest(true, "ask-instance", admin, null, null, "Ask fabric", false, null))).EnsureSuccessStatusCode();
            await Waits.UntilAsync(() => Linked(factory.Hosts).SequenceEqual([holder.Services]), "the link is built on the holder alone", ServingBound);

            (await LinkOwnerAsync(onA)).Should().Match<MatterBridgePreflightItem>(
                item => item.Status == "pass" && item.Detail!.Contains(holder.ReplicaId), "A's display names the holder");
            using (var confirmed = await RemoveFabricAsync(onA, 3))
            {
                confirmed.StatusCode.Should().Be(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync());
            }

            bridge.Removed.Should().Equal([3], "the verb sent on A ran on the holder's session");

            var held = bridge.HoldNextRemove();
            var midVerb = RemoveFabricAsync(onA, 4);
            await held.WaitAsync(AnswerBound);
            factory.Kill(holder.Services);
            factory.CutRedis(holder.Services);
            using (var unconfirmed = await midVerb)
            {
                unconfirmed.StatusCode.Should().Be(HttpStatusCode.GatewayTimeout, await unconfirmed.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(unconfirmed)).Should().Be(MatterBridgeErrorCodes.Unconfirmed, "the holder may have applied it");
            }

            (await IsRunningAsync(factory.Services, holder.ReplicaId)).Should().BeTrue("the dead holder's lease has not run out yet");
            using (var busy = await RemoveFabricAsync(onA, 5))
            {
                busy.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await busy.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(busy)).Should().Be(MatterBridgeErrorCodes.LinkBusy, "nobody took it, so nothing ran");
            }

            (await LinkOwnerAsync(onA)).Status.Should().Be("manual", "an unanswered holder question says nothing about whether one exists");
            bridge.Removed.Should().Equal([3, 4], "the verb nobody took never reached the holder's session");

            var live = factory.Hosts.Where(host => host != holder.Services).ToArray();
            await Waits.UntilAsync(() => Linked(live).Count == 1, "the link is built on one live host", LeaseBound);
            var next = Linked(live).Single();
            var asker = next == factory.Services ? b.Client : onA;
            (await LinkOwnerAsync(asker)).Should().Match<MatterBridgePreflightItem>(
                item => item.Status == "pass" && item.Detail!.Contains(ReplicaIdOf(next)), "the display names the new holder");
            using (var resync = await asker.PostAsync("api/integrations/matter-bridge/resync", null))
            {
                resync.IsSuccessStatusCode.Should().BeTrue(await resync.Content.ReadAsStringAsync());
            }

            using (var notConnected = await RemoveFabricAsync(asker, 6))
            {
                notConnected.StatusCode.Should().Be(HttpStatusCode.BadRequest, await notConnected.Content.ReadAsStringAsync());
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await EndAsync(failure, holder);
        }
    }

    private async Task<(FencedReplica B, Guid Admin)> PrepareAsync(string history)
    {
        await factory.ResetDatabaseAsync();
        var (b, _) = await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        return (b, await AcceptanceSupport.AdministratorAsync(factory, history));
    }

    private async Task TakeTheLinkOnAsync(FencedReplica only)
    {
        var others = factory.Hosts.Where(host => host != only.Services).ToArray();
        var stored = PinnedRead.Read<StoredMediaPlaneSwitches, StoredMediaPlaneSwitches>(only.Services, MediaPlaneReconciler.Type, state => state);
        foreach (var host in others)
        {
            ClusterAcceptanceFactory.FaultsOf(host).Fail(MediaPlaneReconciler.Type);
        }

        var (write, elapsed) = await AcceptanceSupport.TimedAsync(() => only.Client.PutAsJsonAsync(
            "api/admin/media-plane/switches",
            new UpdateMediaPlaneSwitchesRequest(!stored.WebRtc, stored.Fmp4, stored.Transcoding, stored.ForceTranscode)));
        using (write)
        {
            await AcceptanceSupport.AssertAcknowledgedAsync(factory, write, elapsed);
        }

        foreach (var host in others)
        {
            await ReplicaPhases.WaitUntilNotAsync(host, ReplicaPhase.Serving, ReadmissionBound);
        }

        (await UnitKinds.WaitForHolderAsync(factory.Hosts, MatterBridgeLinkOwnedUnit.Key)).Should().BeSameAs(only.Services);
        foreach (var host in others)
        {
            ClusterAcceptanceFactory.FaultsOf(host).ClearAll();
        }

        await factory.AssertAllServingAsync(ReadmissionBound);
    }

    private static List<IServiceProvider> Linked(IEnumerable<IServiceProvider> hosts) =>
        [.. hosts.Where(host => host.GetRequiredService<MatterBridgeIntegrationHost>().LinkForTest is not null)];

    private static async Task<MatterBridgePreflightItem> LinkOwnerAsync(HttpClient client)
    {
        var status = await client.GetFromJsonAsync<MatterBridgeStatusResponse>("api/integrations/matter-bridge");
        return status!.Preflight.Single(item => item.Key == "link-owner");
    }

    private static Task<HttpResponseMessage> RemoveFabricAsync(HttpClient client, int index) =>
        client.PostAsync($"api/integrations/matter-bridge/fabrics/{index}/remove", null);

    private static string ReplicaIdOf(IServiceProvider host) => host.GetRequiredService<IReplicaRequestRelay>().Local.ReplicaId;

    private static async Task<bool> IsRunningAsync(IServiceProvider host, string replicaId) =>
        ReplicaRunning.IsRunning(await host.GetRequiredService<IClusterStatus>().ReadAsync(CancellationToken.None), replicaId);

    private async Task EndAsync(Exception? failure, params FencedReplica?[] replicas)
    {
        var stopFailures = new List<Exception>();
        foreach (var replica in replicas.OfType<FencedReplica>())
        {
            try
            {
                factory.Reconnect(replica.Services);
                await factory.StopReplicaAsync(replica);
            }
            catch (Exception stopFailure)
            {
                stopFailures.Add(stopFailure);
            }
        }

        try
        {
            if (stopFailures.Count > 0)
            {
                throw new AggregateException("A replica of the history did not stop.", failure is null ? stopFailures : [failure, .. stopFailures]);
            }
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }
}
