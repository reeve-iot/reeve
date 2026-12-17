using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class OpenPoolLossAlertsTests
{
    private readonly IOpenAlertReader reader = Substitute.For<IOpenAlertReader>();

    private async Task<IReadOnlySet<string>> OpenAsync(params OpenAlertRef[] open)
    {
        reader.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(open);
        return await new OpenPoolLossAlerts(reader).OpenAsync(CancellationToken.None);
    }

    private static OpenAlertRef Alert(string pool, string? metadata) =>
        new(pool, "plugin.pool_not_connected", new Dictionary<string, string> { ["poolId"] = pool }, metadata);

    [Fact]
    public async Task A_pool_counts_as_lost_when_the_alert_says_no_replica_reaches_it()
    {
        var lost = await OpenAsync(Alert("garage", """{"replicas":["reeve-0","reeve-1"],"poolId":"garage","lostEverywhere":true}"""));

        lost.Should().Equal("garage");
    }

    [Theory]
    [InlineData("""{"replicas":["reeve-1"],"poolId":"garage"}""")]
    [InlineData("""{"replicas":["reeve-1"],"poolId":"garage","lostEverywhere":false}""")]
    [InlineData("not json")]
    [InlineData(null)]
    public async Task An_alert_one_replica_raised_or_one_nobody_can_read_leaves_the_pool_reachable_for_the_others(string? metadata)
    {
        var lost = await OpenAsync(Alert("garage", metadata));

        lost.Should().BeEmpty();
    }

    [Fact]
    public async Task Only_the_pools_lost_everywhere_are_named_among_several_open_alerts()
    {
        var lost = await OpenAsync(
            Alert("garage", """{"replicas":[],"poolId":"garage","lostEverywhere":true}"""),
            Alert("attic", """{"replicas":["reeve-1"],"poolId":"attic"}"""));

        lost.Should().Equal("garage");
    }
}
