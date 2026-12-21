using System.Reflection;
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
        var budget = await Checker(workloads).PhaseBudgetAsync(CancellationToken.None);
        found.IsProgressing(Now.AddMinutes(1), budget).Should().BeTrue();
        found.IsProgressing(Now.AddDays(1), budget).Should().BeFalse("a phase past every budget the walk grants has stalled");
        (await Checker(workloads).ForTypeAsync("zwave", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task The_rollout_of_a_version_is_every_instance_of_the_type_that_runs_it()
    {
        var workloads = TestDbContextFactory.Create(
            nameof(The_rollout_of_a_version_is_every_instance_of_the_type_that_runs_it)).Workloads();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var other = Guid.NewGuid();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), third, "matter", "controller", Now));
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), first, "matter", "controller", Now));
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), second, "matter", "controller", Now));
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), other, "zwave", "controller", Now));

        var abandoned = WorkloadUpdateIntent.Create(Guid.NewGuid(), first, "2.0.0", "2.1.0", Now);
        abandoned.Abandon("Update abandoned by operator (user x) from phase StagingParams.", Now);
        FinishRollback(abandoned);
        var sibling = WorkloadUpdateIntent.Create(Guid.NewGuid(), second, "2.0.0", "2.1.0", Now);
        sibling.Fail("cohort rolled back", Now);
        FinishRollback(sibling);
        var anotherVersion = WorkloadUpdateIntent.Create(Guid.NewGuid(), third, "2.0.0", "2.2.0", Now);
        var anotherType = WorkloadUpdateIntent.Create(Guid.NewGuid(), other, "2.0.0", "2.1.0", Now);
        workloads.WorkloadUpdateIntents.AddRange(abandoned, sibling, anotherVersion, anotherType);
        await workloads.SaveChangesAsync();
        var checker = Checker(workloads);

        var outcome = await checker.RolloutOutcomeAsync("matter", "2.1.0", Now.AddHours(-1), CancellationToken.None);

        outcome.Should().NotBeNull();
        outcome!.State.Should().Be(PluginUpdateOutcomeState.Abandoned, "the operator's abandon on either instance decides the version");
        var standing = await checker.IntentAsync(sibling.Id, CancellationToken.None);
        standing!.PluginTypeId.Should().BeEquivalentTo("matter");
        standing.ToVersion.Should().Be("2.1.0");
        (await checker.RolloutOutcomeAsync("matter", "9.9.9", Now.AddHours(-1), CancellationToken.None)).Should().BeNull();

        (await checker.RolloutOutcomeAsync("zwave", "2.1.0", Now.AddHours(1), CancellationToken.None))!
            .State.Should().Be(PluginUpdateOutcomeState.InProgress, "an update still open belongs to the attempt however late it began");
    }

    [Fact]
    public async Task An_update_that_ended_before_the_attempt_began_is_an_earlier_attempts_and_is_not_read()
    {
        var workloads = TestDbContextFactory.Create(
            nameof(An_update_that_ended_before_the_attempt_began_is_an_earlier_attempts_and_is_not_read)).Workloads();
        var instance = Guid.NewGuid();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), instance, "matter", "controller", Now));
        var earlier = WorkloadUpdateIntent.Create(Guid.NewGuid(), instance, "2.0.0", "2.1.0", Now.AddHours(-3));
        earlier.Fail("health gate timed out", Now.AddHours(-3));
        earlier.MarkRollbackFailed("rollback timed out", Now.AddHours(-2));
        workloads.WorkloadUpdateIntents.Add(earlier);
        await workloads.SaveChangesAsync();
        var checker = Checker(workloads);

        (await checker.RolloutOutcomeAsync("matter", "2.1.0", Now.AddHours(-1), CancellationToken.None)).Should().BeNull();
        (await checker.RolloutOutcomeAsync("matter", "2.1.0", Now.AddHours(-4), CancellationToken.None))!
            .State.Should().Be(PluginUpdateOutcomeState.RollbackFailed);
    }

    internal static void FinishRollback(WorkloadUpdateIntent intent)
    {
        var advance = typeof(WorkloadUpdateIntent).GetMethod("AdvanceTo", BindingFlags.Instance | BindingFlags.NonPublic)!;
        advance.Invoke(intent, [Enum.Parse(advance.GetParameters()[0].ParameterType, "RolledBack"), Now]);
    }

    private static ActivePluginUpdates Checker(WorkloadsDbContext workloads)
        => new(workloads, new WorkloadActiveIntentProvider(new WorkloadUpdateIntentRepository(workloads)), new FixedBackendSilos(1));
}
