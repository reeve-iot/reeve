using AwesomeAssertions;
using Reeve.Application.Widgets;

namespace Reeve.Application.Tests.Widgets;

public sealed class WidgetInstallationCountAggregatorTests
{
    [Fact]
    public void From_empty_returns_zero_for_any_key()
    {
        var aggregator = WidgetInstallationCountAggregator.From([]);

        aggregator.GetCount(Guid.NewGuid(), "any-widget").Should().Be(0);
    }

    [Fact]
    public void From_counts_installations_per_widget()
    {
        var repoId = Guid.NewGuid();
        var keys = new[]
        {
            (repoId, "widget-a"),
            (repoId, "widget-a"),
            (repoId, "widget-a"),
            (repoId, "widget-b"),
        };

        var aggregator = WidgetInstallationCountAggregator.From(keys);

        aggregator.GetCount(repoId, "widget-a").Should().Be(3);
        aggregator.GetCount(repoId, "widget-b").Should().Be(1);
        aggregator.GetCount(repoId, "widget-c").Should().Be(0);
    }

    [Fact]
    public void From_distinguishes_same_widget_id_across_different_repos()
    {
        var repoA = Guid.NewGuid();
        var repoB = Guid.NewGuid();
        var keys = new[]
        {
            (repoA, "shared-widget"),
            (repoA, "shared-widget"),
            (repoB, "shared-widget"),
        };

        var aggregator = WidgetInstallationCountAggregator.From(keys);

        aggregator.GetCount(repoA, "shared-widget").Should().Be(2);
        aggregator.GetCount(repoB, "shared-widget").Should().Be(1);
    }

    [Fact]
    public void From_is_case_sensitive_for_widget_id()
    {
        var repoId = Guid.NewGuid();
        var keys = new[]
        {
            (repoId, "Widget-A"),
            (repoId, "widget-a"),
        };

        var aggregator = WidgetInstallationCountAggregator.From(keys);

        aggregator.GetCount(repoId, "Widget-A").Should().Be(1);
        aggregator.GetCount(repoId, "widget-a").Should().Be(1);
    }
}
