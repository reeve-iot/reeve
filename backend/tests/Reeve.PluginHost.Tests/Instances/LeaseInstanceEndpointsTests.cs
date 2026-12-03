using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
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
            CancellationToken.None).WaitAsync(Guard);

        answer.Should().NotBeNull();
        await WhenCancelled(lease.Lost);
        (await lease.IsStillOwnedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_notice_for_an_instance_the_pool_does_not_have_is_answered()
    {
        await using var rig = await StartAsync();
        var withoutFacade = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(withoutFacade)).WaitAsync(Guard);

        var unknown = await rig.CallAsync(LeaseTargets.Lost, new LeaseLostNotice(Guid.NewGuid(), ["lease-1"]), PoolLeaseJson.Default.LeaseLostNotice, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None).WaitAsync(Guard);
        var unasked = await rig.CallAsync(LeaseTargets.Lost, new LeaseLostNotice(withoutFacade, ["lease-1"]), PoolLeaseJson.Default.LeaseLostNotice, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None).WaitAsync(Guard);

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

        await rig.Pair.B.DisposeAsync().AsTask().WaitAsync(Guard);

        await Task.WhenAll(WhenCancelled(first.Lost), WhenCancelled(second.Lost));
        (await first.IsStillOwnedAsync()).Should().BeFalse();
        (await second.IsStillOwnedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_loss_notice_reaches_a_lease_of_an_instance_that_is_still_ending()
    {
        await using var rig = await StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        var lease = await AcquireAsync(rig, rig.CreateRequest(id, probe, ("start", "block:" + releaseStart)), "resource-1");
        var start = rig.StartInstanceAsync(id);
        try
        {
            await probe.WaitForLineAsync("starting");
            await rig.DisposeInstanceAsync(id).WaitAsync(Guard);
            rig.Host.HostServicesOf(id).Should().BeNull();
            lease.Lost.IsCancellationRequested.Should().BeFalse();

            var answer = await rig.CallAsync(
                LeaseTargets.Lost,
                new LeaseLostNotice(id, ["lease-resource-1"]),
                PoolLeaseJson.Default.LeaseLostNotice,
                PoolProtocolJson.Default.PoolEmpty,
                null,
                CancellationToken.None).WaitAsync(Guard);

            answer.Should().NotBeNull();
            await WhenCancelled(lease.Lost);
            (await lease.IsStillOwnedAsync()).Should().BeFalse();
        }
        finally
        {
            await File.WriteAllTextAsync(releaseStart, "go");
            await rig.Host.WhenCopyEnded(id).WaitAsync(Guard);
            await Assert.ThrowsAsync<PoolCallException>(() => start.WaitAsync(Guard));
        }
    }

    [Fact]
    public async Task The_end_of_the_session_loses_the_leases_of_an_instance_that_is_still_ending()
    {
        await using var rig = await StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        var lease = await AcquireAsync(rig, rig.CreateRequest(id, probe, ("start", "block:" + releaseStart)), "resource-1");
        _ = rig.StartInstanceAsync(id);
        var sessionEnd = Task.CompletedTask;
        try
        {
            await probe.WaitForLineAsync("starting");
            await rig.DisposeInstanceAsync(id).WaitAsync(Guard);
            rig.Host.HostServicesOf(id).Should().BeNull();
            lease.Lost.IsCancellationRequested.Should().BeFalse();

            sessionEnd = rig.Pair.B.DisposeAsync().AsTask();

            await WhenCancelled(lease.Lost);
            (await lease.IsStillOwnedAsync()).Should().BeFalse();
        }
        finally
        {
            await File.WriteAllTextAsync(releaseStart, "go");
            await sessionEnd.WaitAsync(Guard);
            await rig.Host.WhenCopyEnded(id).WaitAsync(Guard);
        }
    }

    [Fact]
    public async Task A_plugin_told_to_release_its_lease_releases_it_when_it_stops()
    {
        var released = new ConcurrentQueue<string>();
        await using var rig = await StartAsync(released);
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("hold-lease", "resource-1"), ("release", "lease")).With(grant => grant with { Facades = [HostFacades.ConnectionOwnership] })).WaitAsync(Guard);
        await rig.StartInstanceAsync(id).WaitAsync(Guard);

        await rig.StopInstanceAsync(id).WaitAsync(Guard);

        released.Should().Equal("lease-resource-1");
        probe.Lines().Should().Contain("lease-released");
    }

    [Fact]
    public async Task A_plugin_not_told_to_release_its_lease_leaves_it_to_the_host()
    {
        var released = new ConcurrentQueue<string>();
        await using var rig = await StartAsync(released);
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("hold-lease", "resource-1")).With(grant => grant with { Facades = [HostFacades.ConnectionOwnership] })).WaitAsync(Guard);
        await rig.StartInstanceAsync(id).WaitAsync(Guard);

        await rig.StopInstanceAsync(id).WaitAsync(Guard);
        await rig.DisposeInstanceAsync(id).WaitAsync(Guard);

        released.Should().BeEmpty();
        probe.Lines().Should().Contain("lease-held").And.NotContain("lease-released");
    }

    private static Task<PoolRig> StartAsync(ConcurrentQueue<string>? released = null) =>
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
                (request, _, _) =>
                {
                    released?.Enqueue(request.LeaseId);
                    return Task.FromResult(new PoolEmpty());
                });
        });

    private static Task<IPluginConnectionLease> AcquireAsync(PoolRig rig, Guid instanceId, string resourceId) =>
        AcquireAsync(rig, rig.CreateRequest(instanceId), resourceId);

    private static async Task<IPluginConnectionLease> AcquireAsync(PoolRig rig, CreateInstanceRequest request, string resourceId)
    {
        await rig.CreateAsync(request.With(grant => grant with { Facades = [HostFacades.ConnectionOwnership] })).WaitAsync(Guard);
        var ownership = ((IPluginHostServices)rig.Host.HostServicesOf(request.InstanceId)!).TryGet<IPluginConnectionOwnership>()!;
        return (await ownership.TryAcquireAsync(resourceId).WaitAsync(Guard))!;
    }

    private static async Task WhenCancelled(CancellationToken token)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.Register(() => signal.TrySetResult());
        await signal.Task.WaitAsync(Guard);
    }
}
