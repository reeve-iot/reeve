using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core;
using Reeve.Workloads.EntityFrameworkCore;
using Reeve.Workloads.Testing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Core.Update;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ActivePluginUpdatePhaseBudgetTests
{
    private static readonly WorkloadUpdateOrchestratorOptions Timeouts = new() { HealthGateMaximumWait = TimeSpan.FromMinutes(1) };
    private static readonly DateTimeOffset Now = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_clustered_roll_is_given_a_turn_for_every_replica_of_the_fleet()
    {
        var budget = ActivePluginUpdates.PhaseBudget(
            new PluginRollOptions { TurnBudgetSeconds = 600, FleetSize = 3 }, Timeouts, clustered: true);

        budget.Should().BeGreaterThan(TimeSpan.FromMinutes(20)).And.Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public void An_unclustered_host_rolls_one_replica_whatever_fleet_size_is_set()
    {
        var budget = ActivePluginUpdates.PhaseBudget(
            new PluginRollOptions { TurnBudgetSeconds = 600, FleetSize = 3 }, Timeouts, clustered: false);

        budget.Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void The_sidecar_timeout_and_gate_stage_budget_apply_when_the_roll_needs_less()
    {
        var timeouts = new WorkloadUpdateOrchestratorOptions
        {
            HealthGateTimeout = TimeSpan.FromMinutes(7),
            HealthGateMaximumWait = TimeSpan.FromMinutes(7),
            RollbackTimeout = TimeSpan.FromMinutes(9),
        };

        var budget = ActivePluginUpdates.PhaseBudget(
            new PluginRollOptions { TurnBudgetSeconds = 60, FleetSize = 2 }, timeouts, clustered: true);

        budget.Should().Be(TimeSpan.FromMinutes(9));
    }

    [Fact]
    public void An_absurd_configuration_saturates_instead_of_throwing()
    {
        var budget = ActivePluginUpdates.PhaseBudget(
            new PluginRollOptions { TurnBudgetSeconds = int.MaxValue, FleetSize = int.MaxValue }, Timeouts, clustered: true);

        budget.Should().Be(TimeSpan.MaxValue);
        new ActivePluginUpdate(Guid.NewGuid(), "1.0.0", Now.AddYears(-1), budget).IsProgressing(Now).Should().BeTrue();
    }

    [Fact]
    public void A_phase_is_progressing_up_to_the_budget_and_stalled_past_it()
    {
        var update = new ActivePluginUpdate(Guid.NewGuid(), "1.0.0", Now - TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));

        update.IsProgressing(Now).Should().BeTrue();
        update.IsProgressing(Now.AddSeconds(1)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, 30)]
    [InlineData(false, 10)]
    public async Task The_clustered_flag_reaches_the_budget_a_read_returns(bool clustered, int expectedMinutes)
    {
        using var host = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var workloads = host.Workloads();
        var member = Guid.NewGuid();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), member, "my-plugin", "controller", Now));
        workloads.WorkloadUpdateIntents.Add(WorkloadUpdateIntent.Create(Guid.NewGuid(), member, "1.0.0", "1.1.0", Now));
        await workloads.SaveChangesAsync();
        var mode = Substitute.For<IOwnershipCoordinationMode>();
        mode.IsClustered.Returns(clustered);
        var reader = new ActivePluginUpdates(
            workloads, new WorkloadActiveIntentProvider(new WorkloadUpdateIntentRepository(workloads)),
            Options.Create(new PluginRollOptions { TurnBudgetSeconds = 600, FleetSize = 3 }), Timeouts, mode);

        var update = await reader.ForTypeAsync("my-plugin", CancellationToken.None);

        update!.PhaseBudget.Should().Be(TimeSpan.FromMinutes(expectedMinutes));
    }

    [Fact]
    public void The_gate_stage_budget_is_the_longest_the_gate_may_run()
    {
        var timeouts = new WorkloadUpdateOrchestratorOptions { HealthGateMaximumWait = TimeSpan.FromHours(2) };

        var budget = ActivePluginUpdates.PhaseBudget(
            new PluginRollOptions { TurnBudgetSeconds = 60, FleetSize = 2 }, timeouts, clustered: true);

        budget.Should().Be(TimeSpan.FromHours(2));
    }
}
