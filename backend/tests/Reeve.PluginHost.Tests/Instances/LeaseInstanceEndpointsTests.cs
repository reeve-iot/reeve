using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class LeaseInstanceEndpointsTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_loss_notice_reaches_the_instances_lease()
    {
        await using var rig = await StartAsync();
        var id = Guid.NewGuid();
        var lease = await AcquireAsync(rig, id, "resource-1");

        var answer = await rig.CallAsync(
            LeaseTargets.Lost,
            new LeaseLostNotice(id, ["lease-resource-1"]),
            PoolLeaseJson.Default.LeaseLostNotice,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            CancellationToken.None);

        answer.Should().NotBeNull();
        await WhenCancelled(lease.Lost);
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_notice_for_an_instance_the_pool_does_not_have_is_answered()
    {
        await using var rig = await StartAsync();
        var withoutFacade = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(withoutFacade));

        var unknown = await rig.CallAsync(LeaseTargets.Lost, new LeaseLostNotice(Guid.NewGuid(), ["lease-1"]), PoolLeaseJson.Default.LeaseLostNotice, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);
        var unasked = await rig.CallAsync(LeaseTargets.Lost, new LeaseLostNotice(withoutFacade, ["lease-1"]), PoolLeaseJson.Default.LeaseLostNotice, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

        unknown.Should().NotBeNull();
        unasked.Should().NotBeNull();
        rig.Host.HostServicesOf(withoutFacade)!.Facades.TryGetCreated<IPluginConnectionOwnership>().Should().BeNull();
    }

    [Fact]
    public async Task The_end_of_the_session_loses_every_lease_of_every_instance()
    {
        await using var rig = await StartAsync();
        var first = await AcquireAsync(rig, Guid.NewGuid(), "resource-1");
        var second = await AcquireAsync(rig, Guid.NewGuid(), "resource-2");

        await rig.Pair.B.DisposeAsync();

        await Task.WhenAll(WhenCancelled(first.Lost), WhenCancelled(second.Lost));
        (await first.IsStillOwnedAsync()).Should().BeFalse();
        (await second.IsStillOwnedAsync()).Should().BeFalse();
    }

    private static Task<PoolRig> StartAsync() =>
        PoolRig.StartAsync(beforeStart: rig =>
        {
            new LeaseInstanceEndpoints().Register(rig.Pair.B, rig.Host);
            rig.Pair.A.Handle(
                LeaseTargets.Acquire,
                PoolLeaseJson.Default.LeaseAcquireRequest,
                PoolLeaseJson.Default.LeaseAcquireResponse,
                (request, _, _) => Task.FromResult(new LeaseAcquireResponse($"lease-{request.ResourceId}", 27_000)));
            rig.Pair.A.Handle(
                LeaseTargets.Release,
                PoolLeaseJson.Default.LeaseReleaseRequest,
                PoolProtocolJson.Default.PoolEmpty,
                (_, _, _) => Task.FromResult(new PoolEmpty()));
        });

    private static async Task<IPluginConnectionLease> AcquireAsync(PoolRig rig, Guid instanceId, string resourceId)
    {
        await rig.CreateAsync(rig.CreateRequest(instanceId) with { Facades = [HostFacades.ConnectionOwnership] });
        var ownership = ((IPluginHostServices)rig.Host.HostServicesOf(instanceId)!).TryGet<IPluginConnectionOwnership>()!;
        return (await ownership.TryAcquireAsync(resourceId))!;
    }

    private static async Task WhenCancelled(CancellationToken token)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.Register(() => signal.TrySetResult());
        await signal.Task.WaitAsync(Guard);
    }
}
