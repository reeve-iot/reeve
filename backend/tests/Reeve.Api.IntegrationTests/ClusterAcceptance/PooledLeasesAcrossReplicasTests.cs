using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Xunit;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PooledLeasesAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string Resource = "bridge-1";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_pooled_instance_holds_its_lease_in_the_pool_and_a_holder_call_for_it_runs_on_the_instance_whichever_replica_sent_the_command()
    {
        await RunAsync("pooled-lease-holder", new Dictionary<string, string> { ["hold-lease"] = Resource, ["holder"] = "record", ["holder-resource"] = Resource }, async (rig, instanceId, deviceId) =>
        {
            await rig.Probe.WaitForLineAsync("lease-held");

            using var fromB = await rig.SendEchoAsync(rig.B, deviceId);
            using var fromC = await rig.SendEchoAsync(rig.C, deviceId);

            fromB.StatusCode.Should().Be(HttpStatusCode.OK, await fromB.Content.ReadAsStringAsync());
            fromC.StatusCode.Should().Be(HttpStatusCode.OK, await fromC.Content.ReadAsStringAsync());
            var lines = rig.Probe.Lines();
            lines.Count(line => line == "holder:ok").Should().Be(2, string.Join(" | ", lines));
            lines.Count(line => line == "holder:PluginHolderUnavailableException:AlreadyForwarded").Should().Be(2, string.Join(" | ", lines));
            lines.Count(line => line == "lease-held").Should().Be(1);
            factory.Mutexes.Of(PluginHolderCalls.LeaseKey(PoolHostArrangement.PluginTypeId, instanceId, Resource)).Should().BeEmpty("the lease of a pooled instance is granted in the pool and takes no cluster mutex");
        });
    }

    [Fact]
    public async Task A_holder_call_for_a_resource_the_pooled_instance_does_not_hold_finds_no_holder_from_either_replica()
    {
        await RunAsync("pooled-lease-no-holder", new Dictionary<string, string> { ["holder"] = "record", ["holder-resource"] = Resource }, async (rig, _, deviceId) =>
        {
            using var fromB = await rig.SendEchoAsync(rig.B, deviceId);
            using var fromC = await rig.SendEchoAsync(rig.C, deviceId);

            fromB.StatusCode.Should().Be(HttpStatusCode.OK, await fromB.Content.ReadAsStringAsync());
            fromC.StatusCode.Should().Be(HttpStatusCode.OK, await fromC.Content.ReadAsStringAsync());
            var lines = rig.Probe.Lines();
            lines.Count(line => line == "holder:PluginHolderUnavailableException:NoHolder").Should().Be(2, string.Join(" | ", lines));
            lines.Should().NotContain("holder:ok");
        });
    }

    [Fact]
    public async Task The_lease_ends_when_the_run_of_the_instance_ends_and_the_next_run_takes_it_again()
    {
        await RunAsync("pooled-lease-reload", new Dictionary<string, string> { ["hold-lease"] = Resource }, async (rig, instanceId, _) =>
        {
            await rig.Probe.WaitForLineAsync("lease-held");

            using var reload = await rig.ReloadAsync(rig.C, instanceId);

            reload.StatusCode.Should().Be(HttpStatusCode.OK, await reload.Content.ReadAsStringAsync());
            await rig.Probe.WaitForLineAsync("lease-held", 2);
            var lines = rig.Probe.Lines().Where(line => line.StartsWith("lease-", StringComparison.Ordinal)).ToList();
            lines.Should().Equal("lease-held", "lease-lost", "lease-held");
            lines.Should().NotContain("lease-refused");
        });
    }

    private async Task RunAsync(string name, IReadOnlyDictionary<string, string> settings, Func<PoolHostArrangement, Guid, Guid, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true, PoolHostArrangement.PluginTypeId, settings);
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
