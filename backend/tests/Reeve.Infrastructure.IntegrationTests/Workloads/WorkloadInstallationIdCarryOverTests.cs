using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Workloads.EntityFrameworkCore;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadInstallationIdCarryOverTests
{
    [Fact]
    public async Task An_installation_with_NO_stored_id_gets_a_fresh_one_rather_than_a_failed_migration()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(An_installation_with_NO_stored_id_gets_a_fresh_one_rather_than_a_failed_migration));

        var workloads = dbContext.Workloads();

        (await workloads.WorkloadInstallation.AsNoTracking().AnyAsync())
            .Should().BeFalse("there was nothing to carry, and the migration must not invent a row");

        var minted = await new EfWorkloadInstallationIdentity(workloads).GetInstallationIdAsync();

        Guid.TryParse(minted, out _).Should().BeTrue();
    }
}
