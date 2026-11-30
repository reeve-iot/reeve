using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadSessionDiagnosticsStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = new("11111111-1111-1111-1111-111111111111");

    private static WorkloadSessionDiagnosticsStore NewStore(ReeveDbContext db, params Guid[] existingInstances)
        => NewStore(db, new WorkloadGatewayOptions(), existingInstances);

    private static WorkloadSessionDiagnosticsStore NewStore(
        ReeveDbContext db, WorkloadGatewayOptions options, params Guid[] existingInstances)
    {
        var scopes = ScopeFactoryForTests.Handing(db, (typeof(IWorkloadInstanceRepository), RepositoryOf(existingInstances)));
        return new WorkloadSessionDiagnosticsStore(
            scopes,
            NullLogger<WorkloadSessionDiagnosticsStore>.Instance,
            Options.Create(options),
            new KnownWorkloadInstanceIds(scopes, TimeProvider.System, NullLogger<KnownWorkloadInstanceIds>.Instance),
            TimeProvider.System);
    }

    private static IWorkloadInstanceRepository RepositoryOf(params Guid[] existingInstances)
    {
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListRefsAsync(Arg.Any<CancellationToken>()).Returns(
            existingInstances.Select(id => new WorkloadInstanceRef(id, Guid.NewGuid(), "plugin", "workload", null)).ToList());
        return repository;
    }

    [Fact]
    public async Task Get_returns_null_when_no_diagnostics_row_exists()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db, Instance);

        var read = await store.GetAsync(Instance, CancellationToken.None);

        read.Should().BeNull("no attempt or disconnect has ever been recorded for this instance");
    }

    [Fact]
    public async Task Record_attempt_then_read_back_the_state_and_detail()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db, Instance);

        await store.RecordAttemptAsync(Instance, WorkloadSessionAttemptState.HelloRejected, "ProtocolIncompatible", CancellationToken.None);

        var read = await store.GetAsync(Instance, CancellationToken.None);
        read.Should().NotBeNull();
        read!.InstanceId.Should().Be(Instance);
        read.LastAttemptState.Should().Be(WorkloadSessionAttemptState.HelloRejected);
        read.LastAttemptDetail.Should().Be("ProtocolIncompatible");
        read.LastAttemptAtUtc.Should().NotBeNull();
        read.LastDisconnectCause.Should().Be(WorkloadSessionDisconnectCause.None);
        read.LastDisconnectAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Record_disconnect_then_read_back_the_cause_and_detail()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db, Instance);

        await store.RecordDisconnectAsync(Instance, WorkloadSessionDisconnectCause.HeartbeatTimeout, "no inbound frame for 90s", CancellationToken.None);

        var read = await store.GetAsync(Instance, CancellationToken.None);
        read.Should().NotBeNull();
        read!.LastDisconnectCause.Should().Be(WorkloadSessionDisconnectCause.HeartbeatTimeout);
        read.LastDisconnectDetail.Should().Be("no inbound frame for 90s");
        read.LastDisconnectAtUtc.Should().NotBeNull();
        read.LastAttemptState.Should().Be(WorkloadSessionAttemptState.None);
    }

    [Fact]
    public async Task Recording_a_second_attempt_upserts_the_same_row_and_overwrites_the_prior_attempt()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db, Instance);

        await store.RecordAttemptAsync(Instance, WorkloadSessionAttemptState.ConnectedAwaitingHello, null, CancellationToken.None);
        await store.RecordAttemptAsync(Instance, WorkloadSessionAttemptState.SessionLive, "session live", CancellationToken.None);

        var read = await store.GetAsync(Instance, CancellationToken.None);
        read!.LastAttemptState.Should().Be(WorkloadSessionAttemptState.SessionLive, "the later attempt overwrites the prior one (single upserted row per instance)");
        read.LastAttemptDetail.Should().Be("session live");
    }

    [Fact]
    public async Task Recording_an_attempt_then_a_disconnect_keeps_both_on_the_same_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db, Instance);

        await store.RecordAttemptAsync(Instance, WorkloadSessionAttemptState.SessionLive, null, CancellationToken.None);
        await store.RecordDisconnectAsync(Instance, WorkloadSessionDisconnectCause.ClientClosed, "session ended", CancellationToken.None);

        var read = await store.GetAsync(Instance, CancellationToken.None);
        read!.LastAttemptState.Should().Be(WorkloadSessionAttemptState.SessionLive, "a disconnect record must not clobber the last attempt state");
        read.LastDisconnectCause.Should().Be(WorkloadSessionDisconnectCause.ClientClosed);
    }

    [Fact]
    public async Task Enum_values_round_trip_through_the_store()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db, Instance);

        await store.RecordAttemptAsync(Instance, WorkloadSessionAttemptState.InstanceIdMismatch409, null, CancellationToken.None);

        db.ChangeTracker.Clear();
        var entity = db.WorkloadSessionDiagnostics.AsNoTracking().Single(d => d.InstanceId == Instance);
        entity.LastAttemptState.Should().Be(WorkloadSessionAttemptState.InstanceIdMismatch409);

        var readModel = await store.GetAsync(Instance, CancellationToken.None);
        readModel!.LastAttemptState.Should().Be(WorkloadSessionAttemptState.InstanceIdMismatch409);
    }

    [Fact]
    public async Task A_long_detail_is_truncated_to_the_persisted_cap_rather_than_throwing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db, Instance);
        var longDetail = new string('x', WorkloadSessionDiagnostics.MaxDetailLength + 500);

        await store.RecordAttemptAsync(Instance, WorkloadSessionAttemptState.HelloRejected, longDetail, CancellationToken.None);

        var read = await store.GetAsync(Instance, CancellationToken.None);
        read!.LastAttemptDetail!.Length.Should().BeLessThanOrEqualTo(WorkloadSessionDiagnostics.MaxDetailLength);
    }

    [Fact]
    public async Task GetGatewayStatus_on_an_empty_store_returns_the_empty_aggregate_not_an_error()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db, Instance);

        var aggregate = await store.GetGatewayStatusAsync(CancellationToken.None);

        aggregate.Should().Be(WorkloadGatewayStatusAggregate.Empty);
        aggregate.RecentHandshakeFailures.Should().BeEmpty();
        aggregate.LastSeenConnectedCount.Should().Be(0);
        aggregate.TotalInstancesWithDiagnostics.Should().Be(0);
    }

    [Fact]
    public async Task GetGatewayStatus_groups_the_failing_instances_and_counts_the_connected_ones()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var badToken = new Guid("22222222-2222-2222-2222-222222222222");
        var mismatch = new Guid("33333333-3333-3333-3333-333333333333");
        var helloReject = new Guid("44444444-4444-4444-4444-444444444444");
        var live1 = new Guid("55555555-5555-5555-5555-555555555555");
        var live2 = new Guid("66666666-6666-6666-6666-666666666666");
        var awaiting = new Guid("77777777-7777-7777-7777-777777777777");
        var store = NewStore(db, badToken, mismatch, helloReject, live1, live2, awaiting);

        await store.RecordAttemptAsync(badToken, WorkloadSessionAttemptState.Unauthorized401BadToken, "revoked token", CancellationToken.None);
        await store.RecordAttemptAsync(mismatch, WorkloadSessionAttemptState.InstanceIdMismatch409, "token bound to another instance", CancellationToken.None);
        await store.RecordAttemptAsync(helloReject, WorkloadSessionAttemptState.HelloRejected, "protocol incompatible", CancellationToken.None);
        await store.RecordAttemptAsync(live1, WorkloadSessionAttemptState.SessionLive, null, CancellationToken.None);
        await store.RecordAttemptAsync(live2, WorkloadSessionAttemptState.SessionLive, null, CancellationToken.None);
        await store.RecordAttemptAsync(awaiting, WorkloadSessionAttemptState.ConnectedAwaitingHello, null, CancellationToken.None);

        var aggregate = await store.GetGatewayStatusAsync(CancellationToken.None);

        aggregate.TotalInstancesWithDiagnostics.Should().Be(6);
        aggregate.LastSeenConnectedCount.Should().Be(2, "two instances' last attempt reached SessionLive");
        aggregate.RecentHandshakeFailures.Select(f => f.InstanceId)
            .Should().BeEquivalentTo(new[] { badToken, mismatch, helloReject },
                "only the definitively-rejected handshakes are failures — ConnectedAwaitingHello + SessionLive are not");
        aggregate.RecentHandshakeFailures.Should().Contain(f =>
            f.InstanceId == badToken && f.LastAttemptState == WorkloadSessionAttemptState.Unauthorized401BadToken && f.LastAttemptDetail == "revoked token");
    }

    [Fact]
    public async Task GetGatewayStatus_carries_the_disconnect_cause_on_a_failing_instance()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db, Instance);
        await store.RecordAttemptAsync(Instance, WorkloadSessionAttemptState.HelloRejected, "bad HELLO", CancellationToken.None);
        await store.RecordDisconnectAsync(Instance, WorkloadSessionDisconnectCause.ProtocolError, "closed on reject", CancellationToken.None);

        var aggregate = await store.GetGatewayStatusAsync(CancellationToken.None);

        var failure = aggregate.RecentHandshakeFailures.Should().ContainSingle().Subject;
        failure.InstanceId.Should().Be(Instance);
        failure.LastAttemptState.Should().Be(WorkloadSessionAttemptState.HelloRejected);
        failure.LastAttemptDetail.Should().Be("bad HELLO");
        failure.LastDisconnectCause.Should().Be(WorkloadSessionDisconnectCause.ProtocolError, "the disconnect cause rides on the failing instance for the panel");
        failure.LastDisconnectAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task GetGatewayStatus_shows_nothing_for_a_deleted_workload_and_deletes_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deleted = new Guid("35f35cf2-424b-446f-94b6-6f584dfcffd1");
        var existing = new Guid("0c73170d-1119-4d05-9bc4-6045b3e5f3e8");
        var seed = NewStore(db, deleted, existing);
        await seed.RecordAttemptAsync(deleted, WorkloadSessionAttemptState.Unauthorized401BadToken, "invalid/expired/revoked token", CancellationToken.None);
        await seed.RecordAttemptAsync(existing, WorkloadSessionAttemptState.SessionLive, null, CancellationToken.None);
        await seed.RecordAttemptAsync(MatterBridgeWellKnownIds.MatterBridge, WorkloadSessionAttemptState.SessionLive, null, CancellationToken.None);
        var store = NewStore(db, existing);

        var aggregate = await store.GetGatewayStatusAsync(CancellationToken.None);

        aggregate.RecentHandshakeFailures.Should().BeEmpty("the failing instance was deleted");
        aggregate.TotalInstancesWithDiagnostics.Should().Be(2);
        (await store.GetAsync(deleted, CancellationToken.None)).Should().NotBeNull("a read never deletes");
    }

    [Fact]
    public async Task An_attempt_for_an_id_that_is_neither_a_workload_nor_the_bridge_leaves_no_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var madeUp = new Guid("deadbeef-0000-4000-8000-000000000001");
        var store = NewStore(db);

        await store.RecordAttemptAsync(madeUp, WorkloadSessionAttemptState.Unauthorized401BadToken, "invalid/expired/revoked token", CancellationToken.None);
        await store.RecordDisconnectAsync(madeUp, WorkloadSessionDisconnectCause.ClientClosed, null, CancellationToken.None);

        (await store.GetAsync(madeUp, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task An_attempt_for_a_workload_instance_and_for_the_bridge_is_recorded()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = NewStore(db, Instance);

        await store.RecordAttemptAsync(Instance, WorkloadSessionAttemptState.Unauthorized401BadToken, "bad", CancellationToken.None);
        await store.RecordAttemptAsync(MatterBridgeWellKnownIds.MatterBridge, WorkloadSessionAttemptState.SessionLive, null, CancellationToken.None);

        (await store.GetAsync(Instance, CancellationToken.None)).Should().NotBeNull();
        (await store.GetAsync(MatterBridgeWellKnownIds.MatterBridge, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task The_prune_pass_removes_the_rows_of_instances_that_no_longer_exist_and_keeps_the_rest()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deleted = new Guid("35f35cf2-424b-446f-94b6-6f584dfcffd1");
        var existing = new Guid("0c73170d-1119-4d05-9bc4-6045b3e5f3e8");
        var justNow = new Guid("12121212-1212-4121-8121-121212121212");
        var old = DateTimeOffset.UtcNow.AddDays(-3);
        foreach (var id in new[] { deleted, existing, MatterBridgeWellKnownIds.MatterBridge })
        {
            var row = WorkloadSessionDiagnostics.Create(id, old);
            row.RecordAttempt(WorkloadSessionAttemptState.SessionLive, null, old);
            db.WorkloadSessionDiagnostics.Add(row);
        }

        var fresh = WorkloadSessionDiagnostics.Create(justNow, DateTimeOffset.UtcNow);
        fresh.RecordAttempt(WorkloadSessionAttemptState.Unauthorized401BadToken, null, DateTimeOffset.UtcNow);
        db.WorkloadSessionDiagnostics.Add(fresh);
        await db.SaveChangesAsync();
        var scopes = ScopeFactoryForTests.Handing(db, (typeof(IWorkloadInstanceRepository), RepositoryOf(existing)));
        var pruner = new WorkloadSessionDiagnosticsPruner(
            scopes, new KnownWorkloadInstanceIds(scopes, TimeProvider.System, NullLogger<KnownWorkloadInstanceIds>.Instance), TimeProvider.System,
            NullLogger<WorkloadSessionDiagnosticsPruner>.Instance);

        var removed = await pruner.PruneAsync(CancellationToken.None);

        removed.Should().Be(1);
        (await db.WorkloadSessionDiagnostics.AsNoTracking().Select(row => row.InstanceId).ToListAsync())
            .Should().BeEquivalentTo(new[] { existing, MatterBridgeWellKnownIds.MatterBridge, justNow },
                "the deleted workload's row goes; the bridge, an existing workload and a row too young to judge stay");
    }

    [Fact]
    public async Task A_failure_after_a_verified_token_is_recorded_for_a_new_instance_even_with_a_stale_known_id_cache()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var brandNew = new Guid("abababab-abab-4bab-8bab-abababababab");
        var store = NewStore(db);
        await store.RecordAttemptAsync(Guid.NewGuid(), WorkloadSessionAttemptState.Unauthorized401BadToken, "x", CancellationToken.None);

        await store.RecordAttemptAsync(brandNew, WorkloadSessionAttemptState.HelloRejected, "protocol incompatible", CancellationToken.None, tokenVerified: true);
        await store.RecordDisconnectAsync(brandNew, WorkloadSessionDisconnectCause.ProtocolError, null, CancellationToken.None, tokenVerified: true);

        var row = await store.GetAsync(brandNew, CancellationToken.None);
        row.Should().NotBeNull("a token bound to the id proves the instance exists, whatever the cache says");
        row!.LastAttemptState.Should().Be(WorkloadSessionAttemptState.HelloRejected);
        row.LastDisconnectCause.Should().Be(WorkloadSessionDisconnectCause.ProtocolError);
    }

    [Fact]
    public async Task The_prune_pass_keeps_every_row_when_the_instance_lookup_fails()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var old = DateTimeOffset.UtcNow.AddDays(-3);
        var row = WorkloadSessionDiagnostics.Create(Instance, old);
        row.RecordAttempt(WorkloadSessionAttemptState.HelloRejected, null, old);
        db.WorkloadSessionDiagnostics.Add(row);
        await db.SaveChangesAsync();
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListRefsAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlyList<WorkloadInstanceRef>>(_ => throw new InvalidOperationException("db down"));
        var scopes = ScopeFactoryForTests.Handing(db, (typeof(IWorkloadInstanceRepository), repository));
        var pruner = new WorkloadSessionDiagnosticsPruner(
            scopes, new KnownWorkloadInstanceIds(scopes, TimeProvider.System, NullLogger<KnownWorkloadInstanceIds>.Instance), TimeProvider.System,
            NullLogger<WorkloadSessionDiagnosticsPruner>.Instance);

        var removed = await pruner.PruneAsync(CancellationToken.None);

        removed.Should().Be(0);
        (await db.WorkloadSessionDiagnostics.AsNoTracking().CountAsync()).Should().Be(1, "an unreadable instance list is no evidence that the instances are gone");
    }

    [Fact]
    public async Task GetGatewayStatus_ignores_a_failure_older_than_the_window_and_lists_a_recent_one()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var stale = new Guid("88888888-8888-8888-8888-888888888888");
        var recent = new Guid("99999999-9999-9999-9999-999999999999");
        var store = NewStore(db, new WorkloadGatewayOptions { RecentHandshakeFailureWindowHours = 24 }, stale, recent);
        var threeDaysAgo = DateTimeOffset.UtcNow.AddDays(-3);
        var staleRow = WorkloadSessionDiagnostics.Create(stale, threeDaysAgo);
        staleRow.RecordAttempt(WorkloadSessionAttemptState.Unauthorized401BadToken, "revoked", threeDaysAgo);
        db.WorkloadSessionDiagnostics.Add(staleRow);
        await db.SaveChangesAsync();
        await store.RecordAttemptAsync(recent, WorkloadSessionAttemptState.Unauthorized401BadToken, "revoked", CancellationToken.None);

        var aggregate = await store.GetGatewayStatusAsync(CancellationToken.None);

        aggregate.RecentHandshakeFailures.Select(failure => failure.InstanceId).Should().Equal(recent);
    }

    [Fact]
    public async Task GetGatewayStatus_shows_every_row_when_the_instance_lookup_fails()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await NewStore(db, Instance).RecordAttemptAsync(Instance, WorkloadSessionAttemptState.HelloRejected, "x", CancellationToken.None);
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListRefsAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlyList<WorkloadInstanceRef>>(_ => throw new InvalidOperationException("db down"));
        var scopes = ScopeFactoryForTests.Handing(db, (typeof(IWorkloadInstanceRepository), repository));
        var store = new WorkloadSessionDiagnosticsStore(
            scopes,
            NullLogger<WorkloadSessionDiagnosticsStore>.Instance,
            Options.Create(new WorkloadGatewayOptions()),
            new KnownWorkloadInstanceIds(scopes, TimeProvider.System, NullLogger<KnownWorkloadInstanceIds>.Instance),
            TimeProvider.System);

        var aggregate = await store.GetGatewayStatusAsync(CancellationToken.None);

        aggregate.RecentHandshakeFailures.Should().ContainSingle();
        (await store.GetAsync(Instance, CancellationToken.None)).Should().NotBeNull("a lookup fault must never erase diagnostics");
    }
}
