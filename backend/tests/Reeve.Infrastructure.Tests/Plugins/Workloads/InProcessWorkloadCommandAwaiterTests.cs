using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class InProcessWorkloadCommandAwaiterTests
{
    private static readonly Guid InstanceA = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid InstanceB = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private readonly InProcessWorkloadCommandAwaiter awaiter = new();

    private static AdapterCommandResponse Response(Guid correlationId, bool success = true) =>
        new(correlationId, success, PayloadJson: "{\"ok\":true}");

    [Fact]
    public async Task Waiter_resolves_on_a_matching_instance_and_correlation()
    {
        var correlation = Guid.NewGuid();
        using var waiter = awaiter.RegisterWaiter(InstanceA, correlation);
        var response = Response(correlation);

        awaiter.TryComplete(InstanceA, response).Should().BeTrue();

        waiter.Completion.IsCompletedSuccessfully.Should().BeTrue();
        (await waiter.Completion).Should().BeSameAs(response);
    }

    [Fact]
    public void A_response_for_a_different_correlation_does_not_complete_this_waiter()
    {
        using var waiter = awaiter.RegisterWaiter(InstanceA, Guid.NewGuid());

        awaiter.TryComplete(InstanceA, Response(Guid.NewGuid())).Should().BeFalse();

        waiter.Completion.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public void A_response_for_the_same_correlation_on_a_different_instance_does_not_complete_this_waiter()
    {
        var correlation = Guid.NewGuid();
        using var waiter = awaiter.RegisterWaiter(InstanceA, correlation);

        awaiter.TryComplete(InstanceB, Response(correlation)).Should().BeFalse();

        waiter.Completion.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public void A_duplicate_response_does_not_throw_and_is_a_noop_after_the_first()
    {
        var correlation = Guid.NewGuid();
        using var waiter = awaiter.RegisterWaiter(InstanceA, correlation);

        awaiter.TryComplete(InstanceA, Response(correlation)).Should().BeTrue();
        var second = awaiter.TryComplete(InstanceA, Response(correlation));
        second.Should().BeFalse();
        waiter.Completion.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public void Registering_and_disposing_leaves_no_leak()
    {
        awaiter.PendingCount.Should().Be(0);

        var waiter = awaiter.RegisterWaiter(InstanceA, Guid.NewGuid());
        awaiter.PendingCount.Should().Be(1);

        waiter.Dispose();
        awaiter.PendingCount.Should().Be(0);
    }

    [Fact]
    public void A_response_arriving_after_dispose_is_a_harmless_noop()
    {
        var correlation = Guid.NewGuid();
        var waiter = awaiter.RegisterWaiter(InstanceA, correlation);
        waiter.Dispose();

        awaiter.TryComplete(InstanceA, Response(correlation)).Should().BeFalse();
        awaiter.PendingCount.Should().Be(0);
    }

    [Fact]
    public void Dispose_is_idempotent_and_does_not_evict_a_superseding_registration()
    {
        var correlation = Guid.NewGuid();
        var first = awaiter.RegisterWaiter(InstanceA, correlation);
        var second = awaiter.RegisterWaiter(InstanceA, correlation);

        first.Completion.IsCanceled.Should().BeTrue();

        first.Dispose();
        first.Dispose();
        awaiter.PendingCount.Should().Be(1);

        awaiter.TryComplete(InstanceA, Response(correlation)).Should().BeTrue();
        second.Completion.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_register_and_complete_across_instances_route_to_the_right_waiter_and_leak_nothing()
    {
        const int n = 200;
        var correlation = Guid.NewGuid();
        var instances = Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToArray();
        var waiters = instances.ToDictionary(id => id, id => awaiter.RegisterWaiter(id, correlation));

        await Parallel.ForEachAsync(instances, async (id, _) =>
        {
            await Task.Yield();
            awaiter.TryComplete(id, Response(correlation, success: true));
        });

        foreach (var id in instances)
        {
            var completion = waiters[id].Completion;
            (await completion).CorrelationId.Should().Be(correlation);
            completion.IsCompletedSuccessfully.Should().BeTrue();
        }

        foreach (var w in waiters.Values)
        {
            w.Dispose();
        }

        awaiter.PendingCount.Should().Be(0);
    }
}
