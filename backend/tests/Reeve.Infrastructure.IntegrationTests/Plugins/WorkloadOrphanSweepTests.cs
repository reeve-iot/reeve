using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;
using Reeve.Workloads.EntityFrameworkCore;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadOrphanSweepTests
{
    private const string PluginTypeId = "camera-go2rtc";

    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly RecordingLifecycle lifecycle = new();

    public WorkloadOrphanSweepTests()
        => systemClock.UtcNow.Returns(new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task A_first_observation_records_the_orphan_and_tears_nothing_down()
    {
        var (sweep, _, workloadInstanceId) = await ArrangeAsync(
            nameof(A_first_observation_records_the_orphan_and_tears_nothing_down));

        var result = await sweep.SweepAsync(CancellationToken.None);

        result.Observed.Should().Equal(workloadInstanceId);
        result.TornDown.Should().BeEmpty();
        lifecycle.UninstalledInstances.Should().BeEmpty();
    }

    [Fact]
    public async Task An_orphan_seen_on_two_consecutive_passes_is_torn_down()
    {
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(
            nameof(An_orphan_seen_on_two_consecutive_passes_is_torn_down));
        var ownerId = await OwnerOfAsync(dbContext, workloadInstanceId);

        await sweep.SweepAsync(CancellationToken.None);
        var second = await sweep.SweepAsync(CancellationToken.None);

        second.TornDown.Should().Equal(workloadInstanceId);
        lifecycle.UninstalledInstances.Should().Equal(ownerId);
        lifecycle.Retentions.Should().Equal(WorkloadRetention.RetainAll);
    }

    [Fact]
    public async Task An_owner_that_comes_back_between_passes_cancels_the_teardown_and_the_memory()
    {
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(
            nameof(An_owner_that_comes_back_between_passes_cancels_the_teardown_and_the_memory));
        var ownerId = await OwnerOfAsync(dbContext, workloadInstanceId);

        await sweep.SweepAsync(CancellationToken.None);

        dbContext.PluginInstances.Add(new PluginInstance(ownerId, PluginTypeId, "Restored", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        var afterRestore = await sweep.SweepAsync(CancellationToken.None);

        afterRestore.Observed.Should().BeEmpty();
        afterRestore.TornDown.Should().BeEmpty();
        lifecycle.UninstalledInstances.Should().BeEmpty();

        dbContext.PluginInstances.RemoveRange(dbContext.PluginInstances.Where(pi => pi.Id == ownerId));
        await dbContext.SaveAllAsync();
        (await sweep.SweepAsync(CancellationToken.None)).TornDown.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Terminating_orphan_is_left_to_the_teardown_pass()
    {
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(
            nameof(A_Terminating_orphan_is_left_to_the_teardown_pass));

        var workloads = dbContext.Workloads();
        var row = await workloads.WorkloadInstances.FirstAsync(w => w.Id == workloadInstanceId);
        row.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, systemClock.UtcNow);
        await dbContext.SaveAllAsync();

        await sweep.SweepAsync(CancellationToken.None);
        var second = await sweep.SweepAsync(CancellationToken.None);

        second.Observed.Should().BeEmpty();
        second.TornDown.Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_whose_owner_is_alive_is_never_observed()
    {
        var (sweep, dbContext, _) = await ArrangeAsync(
            nameof(A_row_whose_owner_is_alive_is_never_observed), orphaned: false);

        await sweep.SweepAsync(CancellationToken.None);
        var second = await sweep.SweepAsync(CancellationToken.None);

        second.Observed.Should().BeEmpty();
        second.TornDown.Should().BeEmpty();
        (await dbContext.Workloads().WorkloadInstances.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_row_owned_by_an_application_is_never_observed()
    {
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(
            nameof(A_row_owned_by_an_application_is_never_observed));
        var ownerId = await OwnerOfAsync(dbContext, workloadInstanceId);
        dbContext.WorkloadApplications.Add(Application(ownerId));
        await dbContext.SaveAllAsync();

        await sweep.SweepAsync(CancellationToken.None);
        var second = await sweep.SweepAsync(CancellationToken.None);

        second.Observed.Should().BeEmpty();
        second.TornDown.Should().BeEmpty();
        lifecycle.UninstalledInstances.Should().BeEmpty();
    }

    [Fact]
    public async Task An_orphan_is_torn_down_where_applications_are_the_only_owners()
    {
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(
            nameof(An_orphan_is_torn_down_where_applications_are_the_only_owners));
        var ownerId = await OwnerOfAsync(dbContext, workloadInstanceId);
        dbContext.PluginInstances.RemoveRange(dbContext.PluginInstances);
        dbContext.WorkloadApplications.Add(Application(Guid.NewGuid()));
        await dbContext.SaveAllAsync();

        await sweep.SweepAsync(CancellationToken.None);
        var second = await sweep.SweepAsync(CancellationToken.None);

        second.Refused.Should().BeFalse();
        second.TornDown.Should().Equal(workloadInstanceId);
        lifecycle.UninstalledInstances.Should().Equal(ownerId);
    }

    [Fact]
    public async Task An_installation_with_no_owner_at_all_refuses_the_whole_pass()
    {
        var (sweep, dbContext, _) = await ArrangeAsync(
            nameof(An_installation_with_no_owner_at_all_refuses_the_whole_pass));

        dbContext.PluginInstances.RemoveRange(dbContext.PluginInstances);
        await dbContext.SaveAllAsync();

        await sweep.SweepAsync(CancellationToken.None);
        var second = await sweep.SweepAsync(CancellationToken.None);

        second.Refused.Should().BeTrue();
        second.TornDown.Should().BeEmpty();
        lifecycle.UninstalledInstances.Should().BeEmpty();
    }

    [Fact]
    public async Task More_orphans_than_the_cap_refuses_the_whole_pass()
    {
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(
            nameof(More_orphans_than_the_cap_refuses_the_whole_pass), orphanCap: 2);

        var workloads = dbContext.Workloads();
        for (var extra = 0; extra < 2; extra++)
        {
            workloads.WorkloadInstances.Add(HealthyWorkload(Guid.NewGuid(), Guid.NewGuid(), $"extra-{extra}"));
        }

        await dbContext.SaveAllAsync();

        await sweep.SweepAsync(CancellationToken.None);
        var second = await sweep.SweepAsync(CancellationToken.None);

        second.Refused.Should().BeTrue();
        second.Observed.Should().HaveCount(3).And.Contain(workloadInstanceId);
        second.TornDown.Should().BeEmpty();
        lifecycle.UninstalledInstances.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_teardown_the_sweep_starts_is_audited()
    {
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(
            nameof(Every_teardown_the_sweep_starts_is_audited));
        var ownerId = await OwnerOfAsync(dbContext, workloadInstanceId);

        await sweep.SweepAsync(CancellationToken.None);
        await sweep.SweepAsync(CancellationToken.None);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<ApplicationAuditEntry>(entry =>
                entry.Action == "workload.orphan.torn_down"
                && entry.EntityId == workloadInstanceId
                && entry.ActorUserId == null
                && entry.Metadata != null
                && entry.Metadata.ToString()!.Contains(ownerId.ToString())),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_swallowed_row_conflict_is_retried_before_orphan_teardown_is_audited()
    {
        var testName = nameof(A_swallowed_row_conflict_is_retried_before_orphan_teardown_is_audited);
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(testName);
        await sweep.SweepAsync(CancellationToken.None);
        await using var peer = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false, ensureCreated: false);
        lifecycle.BeforeFirstUninstallWrite = async id =>
        {
            var concurrent = await peer.Workloads().WorkloadInstances.SingleAsync(row => row.Id == workloadInstanceId);
            concurrent.SetAppliedSpecHash("operator-write", systemClock.UtcNow.AddSeconds(1));
            await peer.Workloads().SaveChangesAsync();
        };

        var result = await sweep.SweepAsync(CancellationToken.None);

        result.TornDown.Should().Contain(workloadInstanceId);
        (await dbContext.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(row => row.Id == workloadInstanceId))
            .State.Should().Be(WorkloadInstanceState.Terminating);
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<ApplicationAuditEntry>(entry => entry.Action == "workload.orphan.torn_down" && entry.EntityId == workloadInstanceId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_teardown_fault_on_one_orphan_leaves_the_others_swept()
    {
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(
            nameof(A_teardown_fault_on_one_orphan_leaves_the_others_swept));
        var faultingOwnerId = await OwnerOfAsync(dbContext, workloadInstanceId);
        lifecycle.FailFor = faultingOwnerId;

        var secondWorkloadId = Guid.NewGuid();
        var secondOwnerId = Guid.NewGuid();
        dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(secondWorkloadId, secondOwnerId, "second"));
        await dbContext.SaveAllAsync();

        await sweep.SweepAsync(CancellationToken.None);
        var second = await sweep.SweepAsync(CancellationToken.None);

        second.TornDown.Should().Equal(secondWorkloadId);
        second.Failed.Select(failure => failure.WorkloadInstanceId).Should().Equal(workloadInstanceId);
        lifecycle.UninstalledInstances.Should().BeEquivalentTo(new[] { faultingOwnerId, secondOwnerId });
    }

    [Fact]
    public async Task A_teardown_timeout_on_one_orphan_leaves_the_others_swept()
    {
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(
            nameof(A_teardown_timeout_on_one_orphan_leaves_the_others_swept));
        lifecycle.FailFor = await OwnerOfAsync(dbContext, workloadInstanceId);
        lifecycle.FailWithTimeout = true;
        var secondWorkloadId = Guid.NewGuid();
        dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(secondWorkloadId, Guid.NewGuid(), "second"));
        await dbContext.SaveAllAsync();

        await sweep.SweepAsync(CancellationToken.None);
        var second = await sweep.SweepAsync(CancellationToken.None);

        second.TornDown.Should().Equal(secondWorkloadId);
        second.Failed.Select(failure => failure.WorkloadInstanceId).Should().Equal(workloadInstanceId);
    }

    [Fact]
    public async Task An_application_that_appears_after_the_pass_read_the_owners_keeps_its_workload()
    {
        var testName = nameof(An_application_that_appears_after_the_pass_read_the_owners_keeps_its_workload);
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(testName);
        var firstOwnerId = await OwnerOfAsync(dbContext, workloadInstanceId);
        var secondOwnerId = Guid.NewGuid();
        dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(Guid.NewGuid(), secondOwnerId, "second"));
        await dbContext.SaveAllAsync();
        await sweep.SweepAsync(CancellationToken.None);
        await using var peer = await TestDbContextFactory.CreateAsync(testName, ensureFresh: false, ensureCreated: false);
        lifecycle.BeforeFirstUninstallWrite = async ownerBeingRemoved =>
        {
            peer.WorkloadApplications.Add(Application(ownerBeingRemoved == firstOwnerId ? secondOwnerId : firstOwnerId));
            await peer.SaveChangesAsync();
        };

        var second = await sweep.SweepAsync(CancellationToken.None);

        second.Observed.Should().HaveCount(2);
        second.TornDown.Should().ContainSingle();
        second.Failed.Should().BeEmpty();
        lifecycle.UninstalledInstances.Should().ContainSingle();
    }

    [Fact]
    public async Task The_step_names_the_workload_it_could_not_tear_down_after_the_others_went()
    {
        var (sweep, dbContext, workloadInstanceId) = await ArrangeAsync(
            nameof(The_step_names_the_workload_it_could_not_tear_down_after_the_others_went));
        lifecycle.FailFor = await OwnerOfAsync(dbContext, workloadInstanceId);
        dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(Guid.NewGuid(), Guid.NewGuid(), "second"));
        await dbContext.SaveAllAsync();
        var step = new WorkloadOrphansStep(sweep);

        (await step.RunAsync(CancellationToken.None)).Should().Be(new StepOutcome.Done());
        var run = () => step.RunAsync(CancellationToken.None);

        (await run.Should().ThrowAsync<AggregateException>()).Which.Message.Should()
            .Contain($"camera of {PluginTypeId} ({workloadInstanceId}): workload provider unreachable").And.NotContain("second");
        lifecycle.UninstalledInstances.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_refused_pass_is_done_and_says_why_nothing_was_removed()
    {
        var (sweep, _, _) = await ArrangeAsync(
            nameof(A_refused_pass_is_done_and_says_why_nothing_was_removed), orphanCap: 0);

        (await new WorkloadOrphansStep(sweep).RunAsync(CancellationToken.None))
            .Should().BeOfType<StepOutcome.Done>().Which.Detail.Should().Contain("nothing was removed");
    }

    private async Task<(WorkloadOrphanSweep Sweep, ReeveDbContext DbContext, Guid WorkloadInstanceId)> ArrangeAsync(
        string testName,
        bool orphaned = true,
        int orphanCap = 5)
    {
        var dbContext = TestDbContextFactory.Create(testName);
        var workloadInstanceId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();

        dbContext.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), "zigbee2mqtt", "Bridge", true, systemClock.UtcNow));
        if (!orphaned)
        {
            dbContext.PluginInstances.Add(new PluginInstance(ownerId, PluginTypeId, "Kamera", true, systemClock.UtcNow));
        }

        dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(workloadInstanceId, ownerId, "camera"));
        await dbContext.SaveAllAsync();

        var repository = new WorkloadInstanceRepository(
            dbContext.Workloads(), Substitute.For<IWorkloadStatusRealtimeNotifier>());
        lifecycle.Repository = repository;
        var sweep = new WorkloadOrphanSweep(
            HostModuleStore.Context(dbContext),
            dbContext,
            lifecycle,
            repository,
            auditWriter,
            new WorkloadOrphanSweepState(),
            Options.Create(new WorkloadOrphanSweepOptions { MaxOrphansPerPass = orphanCap }),
            NullLogger<WorkloadOrphanSweep>.Instance);

        return (sweep, dbContext, workloadInstanceId);
    }

    private Reeve.Domain.Applications.WorkloadApplication Application(Guid id)
        => new(
            id,
            "matter-bridge",
            "Matter bridge",
            new Reeve.Domain.Workloads.ConsentedDeploymentProfile(
                new Dictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements>()),
            null,
            systemClock.UtcNow);

    private static async Task<Guid> OwnerOfAsync(ReeveDbContext dbContext, Guid workloadInstanceId)
        => await dbContext.Workloads().WorkloadInstances.AsNoTracking()
            .Where(workload => workload.Id == workloadInstanceId)
            .Select(workload => workload.GroupInstanceId)
            .FirstAsync();

    private static WorkloadInstance HealthyWorkload(Guid workloadInstanceId, Guid ownerId, string workloadId)
    {
        var now = DateTimeOffset.UtcNow;
        var workload = WorkloadInstance.Create(workloadInstanceId, ownerId, PluginTypeId, workloadId, now);
        workload.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, now);
        workload.TransitionTo(WorkloadInstanceState.Degraded, WorkloadStateReason.HealthLost, null, now);
        return workload;
    }

    private sealed class RecordingLifecycle : IWorkloadLifecycleService
    {
        public Task<WorkloadForgetResult> ForgetAsync(
            Guid workloadInstanceId, Guid? actingUserId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IWorkloadInstanceRepository? Repository { get; set; }

        public List<Guid> UninstalledInstances { get; } = [];

        public List<WorkloadRetention> Retentions { get; } = [];

        public Guid? FailFor { get; set; }

        public bool FailWithTimeout { get; set; }
        public Func<Guid, Task>? BeforeFirstUninstallWrite { get; set; }

        public async Task BeginUninstallAsync(
            Guid pluginInstanceId, WorkloadRetention retention, CancellationToken cancellationToken = default)
        {
            UninstalledInstances.Add(pluginInstanceId);
            Retentions.Add(retention);
            if (pluginInstanceId == FailFor)
            {
                throw FailWithTimeout
                    ? new TaskCanceledException("the workload provider did not answer")
                    : new InvalidOperationException("workload provider unreachable");
            }

            var repository = Repository ?? throw new InvalidOperationException("The test repository was not set.");
            var rows = await repository.ListByPluginInstanceAsync(pluginInstanceId, cancellationToken);
            if (BeforeFirstUninstallWrite is { } beforeWrite)
            {
                BeforeFirstUninstallWrite = null;
                await beforeWrite(pluginInstanceId);
            }

            foreach (var row in rows)
            {
                row.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, DateTimeOffset.UtcNow);
                try
                {
                    await repository.UpdateAsync(row, cancellationToken);
                }
                catch (WorkloadConcurrencyConflictException)
                {
                }
            }
        }

        public Task<WorkloadMaterializeResult> MaterializeAsync(
            WorkloadGroupInstall install, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SuspendAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ResumeAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<WorkloadGroupAdoptOutcome> AdoptGroupAsync(
            string moduleId, string sourceKey, string? installedVersion, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> PinAttachmentAsync(
            Guid workloadInstanceId, Reeve.Workloads.Abstractions.Domain.Network.WorkloadAttachmentPin? pin,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task SetParametersAsync(
            Guid workloadInstanceId, IReadOnlyDictionary<string, string?> resolvedParameters,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> CompleteTeardownAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }
}
