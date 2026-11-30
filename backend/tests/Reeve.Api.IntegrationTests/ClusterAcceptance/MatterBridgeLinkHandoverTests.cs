using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class MatterBridgeLinkHandoverTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private readonly HttpClient host = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        host.Dispose();
    }

    [Fact]
    public async Task One_link_runs_on_one_host_and_is_built_fresh_on_another_when_its_holder_fences()
    {
        await factory.ResetDatabaseAsync();
        var (b, _) = await factory.PeersAsync();
        var admin = await AcceptanceSupport.AdministratorAsync(factory, "matter-handover");
        var hosts = factory.Hosts;
        Exception? failure = null;
        try
        {
            (await host.PutAsJsonAsync("api/integrations/matter-bridge",
                new UpdateMatterBridgeConfigRequest(true, "handover-instance", admin, null, null, "Handover fabric", false, null)))
                .EnsureSuccessStatusCode();
            await Waits.UntilAsync(() => Linked(hosts).Count == 1, "the link is up on exactly one host");
            var holder = Linked(hosts).Single();
            var first = LinkOf(holder)!;
            first.Options.InstanceId.Should().Be("handover-instance");

            ClusterAcceptanceFactory.FaultsOf(holder).Fail(MediaPlaneReconciler.Type);
            var writer = ClientOf(holder, b);
            var (write, elapsed) = await AcceptanceSupport.TimedAsync(() => writer.PutAsJsonAsync(
                "api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(false, true, false)));
            using (write)
            {
                await AcceptanceSupport.AssertAcknowledgedAsync(factory, write, elapsed);
            }

            await ReplicaPhases.WaitUntilNotAsync(holder, ReplicaPhase.Serving, Bound);

            await Waits.UntilAsync(
                () => LinkOf(holder) is null && Linked(hosts).Count == 1, "the link moved to exactly one other host");
            var next = Linked(hosts).Single();
            next.Should().NotBeSameAs(holder);
            LinkOf(next).Should().NotBeSameAs(first);
            LinkOf(next)!.Options.InstanceId.Should().Be("handover-instance");
            holder.GetRequiredService<IMatterBridgeLinkGate>().IsOwner.Should().BeFalse();
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }

        await Waits.UntilAsync(() => Linked(hosts).Count == 1, "one link runs once the fenced host rejoined");
    }

    private static List<IServiceProvider> Linked(IReadOnlyList<IServiceProvider> hosts) =>
        [.. hosts.Where(candidate => LinkOf(candidate) is not null)];

    private static MatterBridgeIntegrationHost.RunningLink? LinkOf(IServiceProvider candidate) =>
        candidate.GetRequiredService<MatterBridgeIntegrationHost>().LinkForTest;

    private HttpClient ClientOf(IServiceProvider holder, FencedReplica b) =>
        holder == factory.Services ? b.Client : host;
}
