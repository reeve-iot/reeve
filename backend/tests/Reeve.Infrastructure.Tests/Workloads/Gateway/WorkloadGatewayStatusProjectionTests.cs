using AwesomeAssertions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class WorkloadGatewayStatusProjectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromHours(24);

    private static WorkloadSessionDiagnostics Row(Guid id, WorkloadSessionAttemptState state, TimeSpan age)
    {
        var row = WorkloadSessionDiagnostics.Create(id, Now - age);
        row.RecordAttempt(state, "detail", Now - age);
        return row;
    }

    [Fact]
    public void A_failure_older_than_the_window_is_neither_counted_nor_listed_while_a_recent_one_is()
    {
        var stale = Guid.NewGuid();
        var recent = Guid.NewGuid();
        var rows = new[]
        {
            Row(stale, WorkloadSessionAttemptState.Unauthorized401BadToken, TimeSpan.FromDays(32)),
            Row(recent, WorkloadSessionAttemptState.Unauthorized401BadToken, TimeSpan.FromHours(2)),
        };

        var aggregate = WorkloadGatewayStatusProjection.Aggregate(rows, Now, Window);

        aggregate.RecentHandshakeFailures.Select(failure => failure.InstanceId).Should().Equal(recent);
        aggregate.RecentHandshakeFailures.Should().NotContain(failure => failure.InstanceId == stale);
    }

    [Fact]
    public void A_failure_just_inside_the_window_is_listed_and_just_outside_is_not()
    {
        var inside = Guid.NewGuid();
        var outside = Guid.NewGuid();
        var rows = new[]
        {
            Row(inside, WorkloadSessionAttemptState.HelloRejected, Window - TimeSpan.FromMinutes(1)),
            Row(outside, WorkloadSessionAttemptState.HelloRejected, Window + TimeSpan.FromMinutes(1)),
        };

        var aggregate = WorkloadGatewayStatusProjection.Aggregate(rows, Now, Window);

        aggregate.RecentHandshakeFailures.Select(failure => failure.InstanceId).Should().Equal(inside);
    }

    [Fact]
    public void The_window_follows_the_configured_length()
    {
        var id = Guid.NewGuid();
        var rows = new[] { Row(id, WorkloadSessionAttemptState.InstanceIdMismatch409, TimeSpan.FromHours(30)) };

        WorkloadGatewayStatusProjection.Aggregate(rows, Now, TimeSpan.FromHours(24)).RecentHandshakeFailures.Should().BeEmpty();
        WorkloadGatewayStatusProjection.Aggregate(rows, Now, TimeSpan.FromHours(48)).RecentHandshakeFailures.Should().ContainSingle();
    }

    [Fact]
    public void An_old_failure_still_counts_as_an_instance_with_diagnostics_but_a_live_one_is_connected()
    {
        var rows = new[]
        {
            Row(Guid.NewGuid(), WorkloadSessionAttemptState.Unauthorized401BadToken, TimeSpan.FromDays(10)),
            Row(Guid.NewGuid(), WorkloadSessionAttemptState.SessionLive, TimeSpan.FromDays(10)),
        };

        var aggregate = WorkloadGatewayStatusProjection.Aggregate(rows, Now, Window);

        aggregate.TotalInstancesWithDiagnostics.Should().Be(2);
        aggregate.LastSeenConnectedCount.Should().Be(1);
        aggregate.RecentHandshakeFailures.Should().BeEmpty();
    }

    [Fact]
    public void Failures_list_the_freshest_first()
    {
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var rows = new[]
        {
            Row(older, WorkloadSessionAttemptState.HelloRejected, TimeSpan.FromHours(10)),
            Row(newer, WorkloadSessionAttemptState.HelloRejected, TimeSpan.FromHours(1)),
        };

        WorkloadGatewayStatusProjection.Aggregate(rows, Now, Window).RecentHandshakeFailures
            .Select(failure => failure.InstanceId).Should().Equal(newer, older);
    }

    [Fact]
    public void A_row_for_an_instance_that_no_longer_exists_is_not_visible_and_the_input_is_left_alone()
    {
        var deleted = Guid.NewGuid();
        var live = Guid.NewGuid();
        var rows = new List<WorkloadSessionDiagnostics>
        {
            Row(deleted, WorkloadSessionAttemptState.Unauthorized401BadToken, TimeSpan.FromHours(1)),
            Row(live, WorkloadSessionAttemptState.SessionLive, TimeSpan.FromHours(1)),
        };

        var visible = WorkloadGatewayStatusProjection.Visible(rows, new HashSet<Guid> { live });

        visible.Select(row => row.InstanceId).Should().Equal(live);
        rows.Should().HaveCount(2, "a read only filters; deleting is the maintenance pass's job");
        WorkloadGatewayStatusProjection.Aggregate(visible, Now, Window).RecentHandshakeFailures.Should().BeEmpty();
    }
}
