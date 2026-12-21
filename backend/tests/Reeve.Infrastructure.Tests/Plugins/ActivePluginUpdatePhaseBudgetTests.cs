using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.BackendCluster;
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
    public void A_roll_is_given_a_turn_for_every_active_silo()
    {
        var budget = ActivePluginUpdates.PhaseBudget(
            new PluginRollOptions { TurnBudgetSeconds = 600 }, Timeouts, activeSilos: 3);

        budget.Should().BeGreaterThan(TimeSpan.FromMinutes(20)).And.Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public void A_single_silo_is_given_one_turn()
    {
        var budget = ActivePluginUpdates.PhaseBudget(
            new PluginRollOptions { TurnBudgetSeconds = 600 }, Timeouts, activeSilos: 1);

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
            new PluginRollOptions { TurnBudgetSeconds = 60 }, timeouts, activeSilos: 2);

        budget.Should().Be(TimeSpan.FromMinutes(9));
    }

    [Fact]
    public void An_absurd_configuration_saturates_instead_of_throwing()
    {
        var budget = ActivePluginUpdates.PhaseBudget(
            new PluginRollOptions { TurnBudgetSeconds = int.MaxValue }, Timeouts, activeSilos: int.MaxValue);

        budget.Should().Be(TimeSpan.MaxValue);
        new ActivePluginUpdate(Guid.NewGuid(), "1.0.0", Now.AddYears(-1)).IsProgressing(Now, budget).Should().BeTrue();
    }

    [Fact]
    public void A_phase_is_progressing_up_to_the_budget_and_stalled_past_it()
    {
        var update = new ActivePluginUpdate(Guid.NewGuid(), "1.0.0", Now - TimeSpan.FromMinutes(5));
        var budget = TimeSpan.FromMinutes(5);

        update.IsProgressing(Now, budget).Should().BeTrue();
        update.IsProgressing(Now.AddSeconds(1), budget).Should().BeFalse();
    }

    [Theory]
    [InlineData(3, 30)]
    [InlineData(1, 10)]
    public async Task The_active_silo_count_reaches_the_budget_a_read_returns(int activeSilos, int expectedMinutes)
    {
        using var host = await HostWithOpenUpdateAsync();
        var silos = Substitute.For<IBackendSilos>();
        silos.CountActiveAsync(Arg.Any<CancellationToken>()).Returns(activeSilos);

        var budget = await Reader(host, silos).PhaseBudgetAsync(CancellationToken.None);

        budget.Should().Be(TimeSpan.FromMinutes(expectedMinutes));
    }

    [Fact]
    public async Task A_backend_cluster_that_cannot_be_read_fails_the_read()
    {
        using var host = await HostWithOpenUpdateAsync();
        var silos = Substitute.For<IBackendSilos>();
        silos.CountActiveAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new Reeve.Application.Workflows.WorkflowHostStartingException("starting"));

        var read = () => Reader(host, silos).PhaseBudgetAsync(CancellationToken.None);

        await read.Should().ThrowAsync<Reeve.Application.Workflows.WorkflowHostStartingException>();
    }

    [Fact]
    public async Task Reading_the_open_update_of_a_type_does_not_read_the_backend_cluster()
    {
        using var host = await HostWithOpenUpdateAsync();
        var silos = Substitute.For<IBackendSilos>();

        var update = await Reader(host, silos).ForTypeAsync("my-plugin", CancellationToken.None);

        update!.ToVersion.Should().Be("1.1.0");
        await silos.DidNotReceiveWithAnyArgs().CountActiveAsync(default);
    }

    private static async Task<ReeveDbContext> HostWithOpenUpdateAsync()
    {
        var host = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var workloads = host.Workloads();
        var member = Guid.NewGuid();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), member, "my-plugin", "controller", Now));
        workloads.WorkloadUpdateIntents.Add(WorkloadUpdateIntent.Create(Guid.NewGuid(), member, "1.0.0", "1.1.0", Now));
        await workloads.SaveChangesAsync();
        return host;
    }

    private static ActivePluginUpdates Reader(ReeveDbContext host, IBackendSilos silos)
    {
        var workloads = host.Workloads();
        return new ActivePluginUpdates(
            workloads, new WorkloadActiveIntentProvider(new WorkloadUpdateIntentRepository(workloads)), silos,
            Options.Create(new PluginRollOptions { TurnBudgetSeconds = 600 }), Timeouts);
    }

    [Fact]
    public void The_gate_stage_budget_is_the_longest_the_gate_may_run()
    {
        var timeouts = new WorkloadUpdateOrchestratorOptions { HealthGateMaximumWait = TimeSpan.FromHours(2) };

        var budget = ActivePluginUpdates.PhaseBudget(
            new PluginRollOptions { TurnBudgetSeconds = 60 }, timeouts, activeSilos: 2);

        budget.Should().Be(TimeSpan.FromHours(2));
    }
}
