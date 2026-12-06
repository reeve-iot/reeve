using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolOutputReportTests
{
    [Fact]
    public void A_tail_that_fills_the_budget_and_has_over_long_lines_stays_within_the_limit()
    {
        var older = new string('a', 1000);
        var newer = new string('b', PoolCallLimits.MaxErrorMessageLength - older.Length - " | ".Length);
        string[] lines = ["huge " + new string('y', PoolCallLimits.MaxErrorMessageLength), older, newer, "huge " + new string('z', PoolCallLimits.MaxErrorMessageLength)];

        var report = PoolOutputReport.Format(lines);

        report.Length.Should().BeLessThanOrEqualTo(PoolCallLimits.MaxErrorMessageLength);
        report.Should().Contain(newer).And.EndWith("2 lines too long to show");
    }

    [Fact]
    public void Lines_are_shown_in_the_order_they_were_written()
    {
        var report = PoolOutputReport.Format(["first", "second", "third"]);

        report.Should().Be("first | second | third");
    }
}
