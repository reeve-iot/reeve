using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceHistoryMetricFilterTests
{
    private static string FilterSql(string metricName)
    {
        using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=unused")
            .Options);
        return DeviceService.WhereMetricName(db.TelemetrySamples, metricName).ToQueryString();
    }

    [Fact]
    public void A_lower_case_name_is_one_equality_without_an_array_parameter()
    {
        var sql = FilterSql("power");

        sql.Should().Contain("-- @metricName='power'");
        sql.Should().Contain("\"MetricName\" = @metricName");
        sql.Should().NotContain("ANY");
        sql.Should().NotContain(" OR ");
    }

    [Fact]
    public void A_mixed_case_name_matches_both_spellings_without_an_array_parameter()
    {
        var sql = FilterSql("Power");

        sql.Should().Contain("-- @metricName='Power'");
        sql.Should().Contain("-- @lower='power'");
        sql.Should().Contain("\"MetricName\" = @metricName OR");
        sql.Should().Contain("\"MetricName\" = @lower");
        sql.Should().NotContain("ANY");
    }
}
