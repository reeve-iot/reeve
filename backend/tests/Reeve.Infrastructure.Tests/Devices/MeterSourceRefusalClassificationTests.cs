using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class MeterSourceRefusalClassificationTests
{
    private const string MeterSourceConstraint = "FK_utility_meters_logical_devices_SourceDeviceId";

    [Theory]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation, MeterSourceConstraint, true)]
    [InlineData(PostgresErrorCodes.RestrictViolation, MeterSourceConstraint, true)]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation, "FK_device_sources_logical_devices_LogicalDeviceId", false)]
    [InlineData(PostgresErrorCodes.UniqueViolation, MeterSourceConstraint, false)]
    public void Only_a_refusal_by_the_meter_source_key_reads_as_a_meter_refusal(string sqlState, string constraint, bool expected)
    {
        using var dbContext = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused").Options);
        var failure = new DbUpdateException("save", new PostgresException("refused", "ERROR", "ERROR", sqlState, constraintName: constraint));

        LogicalDeviceRemoval.IsMeterSourceRefusal(dbContext, failure).Should().Be(expected);
    }
}
