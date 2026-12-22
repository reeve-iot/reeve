using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Core.Update;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ActivePluginUpdatePhaseBudgetTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(7, 9, 9)]
    [InlineData(120, 9, 120)]
    public void A_phase_may_take_the_longer_of_the_health_gate_and_the_rollback(int gateMinutes, int rollbackMinutes, int expectedMinutes)
    {
        using var host = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var updates = new ActivePluginUpdates(host.Workloads(), Substitute.For<IActiveWorkloadIntentProvider>(), new WorkloadUpdateOrchestratorOptions
        {
            HealthGateTimeout = TimeSpan.FromMinutes(7),
            HealthGateMaximumWait = TimeSpan.FromMinutes(gateMinutes),
            RollbackTimeout = TimeSpan.FromMinutes(rollbackMinutes),
        });

        updates.PhaseBudget.Should().Be(TimeSpan.FromMinutes(expectedMinutes));
    }

    [Fact]
    public void A_phase_is_progressing_up_to_the_budget_and_stalled_past_it()
    {
        var update = new ActivePluginUpdate(Guid.NewGuid(), "1.0.0", Now - TimeSpan.FromMinutes(5));
        var budget = TimeSpan.FromMinutes(5);

        update.IsProgressing(Now, budget).Should().BeTrue();
        update.IsProgressing(Now.AddSeconds(1), budget).Should().BeFalse();
    }
}
