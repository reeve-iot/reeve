using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class KnownWorkloadInstanceIdsTests
{
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 10, 12, 12, 0, 0, TimeSpan.Zero));
    private readonly IWorkloadInstanceRepository repository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly List<Guid> existing = [];
    private int reads;

    private KnownWorkloadInstanceIds Create()
    {
        repository.ListRefsAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            reads++;
            return existing.Select(id => new WorkloadInstanceRef(id, Guid.NewGuid(), "plugin", "workload", null)).ToList();
        });
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(IWorkloadInstanceRepository)).Returns(repository);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        return new KnownWorkloadInstanceIds(factory, time, NullLogger<KnownWorkloadInstanceIds>.Instance);
    }

    [Fact]
    public async Task A_workload_instance_is_known_and_a_made_up_id_is_not()
    {
        var workload = Guid.NewGuid();
        existing.Add(workload);
        var known = Create();

        (await known.IsKnownAsync(workload, CancellationToken.None)).Should().BeTrue();
        (await known.IsKnownAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task The_bridge_is_known_without_any_query()
    {
        var known = Create();

        (await known.IsKnownAsync(MatterBridgeWellKnownIds.MatterBridge, CancellationToken.None)).Should().BeTrue();
        reads.Should().Be(0);
    }

    [Fact]
    public async Task A_known_id_is_answered_from_the_snapshot_without_another_query()
    {
        var workload = Guid.NewGuid();
        existing.Add(workload);
        var known = Create();
        await known.IsKnownAsync(workload, CancellationToken.None);
        var afterFirst = reads;

        time.Advance(TimeSpan.FromSeconds(30));
        (await known.IsKnownAsync(workload, CancellationToken.None)).Should().BeTrue();

        reads.Should().Be(afterFirst);
    }

    [Fact]
    public async Task A_flood_of_made_up_ids_costs_one_query_per_refresh_interval()
    {
        var known = Create();
        await known.IsKnownAsync(Guid.NewGuid(), CancellationToken.None);
        var afterFirst = reads;

        for (var i = 0; i < 200; i++)
        {
            (await known.IsKnownAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
        }

        reads.Should().Be(afterFirst, "inside the refresh interval a miss is answered from the snapshot");

        time.Advance(KnownWorkloadInstanceIds.MinRefreshInterval + TimeSpan.FromSeconds(1));
        await known.IsKnownAsync(Guid.NewGuid(), CancellationToken.None);
        reads.Should().Be(afterFirst + 1);
    }

    [Fact]
    public async Task A_workload_created_after_the_snapshot_is_known_once_the_refresh_interval_has_passed()
    {
        var known = Create();
        await known.IsKnownAsync(Guid.NewGuid(), CancellationToken.None);
        var created = Guid.NewGuid();
        existing.Add(created);

        time.Advance(KnownWorkloadInstanceIds.MinRefreshInterval + TimeSpan.FromSeconds(1));

        (await known.IsKnownAsync(created, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_read_never_vouches_for_an_unseen_id()
    {
        var known = Create();
        repository.ListRefsAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlyList<WorkloadInstanceRef>>(_ => throw new InvalidOperationException("db down"));

        (await known.IsKnownAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_failing_lookup_is_not_retried_inside_the_refresh_interval()
    {
        var failures = 0;
        var known = Create();
        repository.ListRefsAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlyList<WorkloadInstanceRef>>(_ =>
        {
            failures++;
            throw new InvalidOperationException("db down");
        });

        for (var i = 0; i < 100; i++)
        {
            (await known.IsKnownAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
        }

        failures.Should().Be(1, "a handshake must not queue behind repeated attempts against a failing store");
        time.Advance(KnownWorkloadInstanceIds.MinRefreshInterval + TimeSpan.FromSeconds(1));
        await known.IsKnownAsync(Guid.NewGuid(), CancellationToken.None);
        failures.Should().Be(2);
    }

    [Fact]
    public async Task A_second_caller_does_not_wait_for_a_lookup_in_flight()
    {
        var release = new TaskCompletionSource<IReadOnlyList<WorkloadInstanceRef>>();
        var known = Create();
        repository.ListRefsAsync(Arg.Any<CancellationToken>()).Returns(_ => release.Task);

        var first = known.IsKnownAsync(Guid.NewGuid(), CancellationToken.None);
        var second = await known.IsKnownAsync(Guid.NewGuid(), CancellationToken.None);

        second.Should().BeFalse();
        first.IsCompleted.Should().BeFalse("the first caller is still waiting on the store");
        release.SetResult([]);
        (await first).Should().BeFalse();
    }

    [Fact]
    public async Task A_deleted_instance_stops_being_known_once_the_snapshot_ages_out()
    {
        var workload = Guid.NewGuid();
        existing.Add(workload);
        var known = Create();
        (await known.IsKnownAsync(workload, CancellationToken.None)).Should().BeTrue();

        existing.Clear();
        time.Advance(KnownWorkloadInstanceIds.MaxAge + TimeSpan.FromSeconds(1));

        (await known.IsKnownAsync(workload, CancellationToken.None)).Should().BeFalse();
    }
}
