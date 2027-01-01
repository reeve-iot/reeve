using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core;
using Reeve.Workloads.EntityFrameworkCore;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class ActivePluginUpdatesTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);
    private readonly Guid repositoryId = Guid.NewGuid();

    [Fact]
    public async Task An_open_update_is_found_with_the_source_in_another_format()
    {
        var workloads = TestDbContextFactory.Create(
            nameof(An_open_update_is_found_with_the_source_in_another_format)).Workloads();
        var instanceId = Guid.NewGuid();
        var intentId = Guid.NewGuid();
        workloads.WorkloadGroups.Add(WorkloadGroup.Record("matter", repositoryId.ToString("B").ToUpperInvariant(), "2.0.0", Now));
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), instanceId, "matter", "controller", Now));
        workloads.WorkloadUpdateIntents.Add(WorkloadUpdateIntent.Create(intentId, instanceId, "2.0.0", "2.1.0", Now));
        await workloads.SaveChangesAsync();

        var found = await Checker(workloads).ForRepositoryAsync(repositoryId, CancellationToken.None);

        found.Should().Be(intentId);
    }

    [Fact]
    public async Task Ended_updates_other_sources_and_later_rows_find_nothing()
    {
        var workloads = TestDbContextFactory.Create(nameof(Ended_updates_other_sources_and_later_rows_find_nothing)).Workloads();
        workloads.WorkloadGroups.Add(WorkloadGroup.Record("matter", repositoryId.ToString(), "2.0.0", Now));
        workloads.WorkloadGroups.Add(WorkloadGroup.Record("zwave", Guid.NewGuid().ToString(), "1.0.0", Now));

        var ended = Guid.NewGuid();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), ended, "matter", "controller", Now));
        var intent = WorkloadUpdateIntent.Create(Guid.NewGuid(), ended, "2.0.0", "2.1.0", Now);
        intent.Fail("health gate timed out", Now);
        intent.MarkRollbackFailed("rollback timed out", Now);
        workloads.WorkloadUpdateIntents.Add(intent);

        var elsewhere = Guid.NewGuid();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), elsewhere, "zwave", "controller", Now));
        workloads.WorkloadUpdateIntents.Add(WorkloadUpdateIntent.Create(Guid.NewGuid(), elsewhere, "1.0.0", "1.1.0", Now));

        var mixed = Guid.NewGuid();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), mixed, "matter", "b-second", Now));
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), mixed, "zwave", "a-first", Now));
        workloads.WorkloadUpdateIntents.Add(WorkloadUpdateIntent.Create(Guid.NewGuid(), mixed, "2.0.0", "2.1.0", Now));
        await workloads.SaveChangesAsync();

        var found = await Checker(workloads).ForRepositoryAsync(repositoryId, CancellationToken.None);

        found.Should().BeNull();
    }

    [Fact]
    public async Task The_types_open_update_is_read_with_where_it_rolls_and_when_its_phase_began()
    {
        var workloads = TestDbContextFactory.Create(
            nameof(The_types_open_update_is_read_with_where_it_rolls_and_when_its_phase_began)).Workloads();
        var open = Guid.NewGuid();
        var intentId = Guid.NewGuid();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), open, "matter", "controller", Now));
        workloads.WorkloadUpdateIntents.Add(WorkloadUpdateIntent.Create(intentId, open, "2.0.0", "2.1.0", Now));
        var ended = Guid.NewGuid();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), ended, "zwave", "controller", Now));
        var done = WorkloadUpdateIntent.Create(Guid.NewGuid(), ended, "1.0.0", "1.1.0", Now);
        done.Fail("health gate timed out", Now);
        done.MarkRollbackFailed("rollback timed out", Now);
        workloads.WorkloadUpdateIntents.Add(done);
        await workloads.SaveChangesAsync();

        var found = await Checker(workloads).ForTypeAsync("matter", CancellationToken.None);

        found.Should().NotBeNull();
        found!.IntentId.Should().Be(intentId);
        found.ToVersion.Should().Be("2.1.0");
        var budget = Checker(workloads).PhaseBudget;
        found.IsProgressing(Now.AddMinutes(1), budget).Should().BeTrue();
        found.IsProgressing(Now.AddDays(1), budget).Should().BeFalse("a phase past every budget the walk grants has stalled");
        (await Checker(workloads).ForTypeAsync("zwave", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task The_source_of_a_types_containers_is_the_one_its_module_was_recorded_from()
    {
        var workloads = TestDbContextFactory.Create(
            nameof(The_source_of_a_types_containers_is_the_one_its_module_was_recorded_from)).Workloads();
        workloads.WorkloadGroups.Add(WorkloadGroup.Record("matter", repositoryId.ToString(), "2.0.0", Now));
        await workloads.SaveChangesAsync();

        (await Checker(workloads).ContainerSourceAsync("matter", CancellationToken.None)).Should().Be(repositoryId.ToString());
        (await Checker(workloads).ContainerSourceAsync("zwave", CancellationToken.None)).Should().BeNull();
    }

    private static ActivePluginUpdates Checker(WorkloadsDbContext workloads)
        => new(workloads, new WorkloadActiveIntentProvider(new WorkloadUpdateIntentRepository(workloads)));
}
