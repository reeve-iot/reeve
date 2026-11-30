using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Gateway;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadSettingsWriteLockTests
{
    [Fact]
    public async Task The_sequence_refuses_to_run_outside_a_transaction()
    {
        await using var db = await TestDbContextFactory.CreateAsync("workload_settings_write_lock");
        var sequence = new WorkloadSettingsWriteLock(db);

        var act = async () => await sequence.RunAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*inside a transaction*");
    }
}
