using AwesomeAssertions;
using Reeve.Domain.Alerts;

namespace Reeve.Domain.Tests.Alerts;

public sealed class AlertDeliveryTextTests
{
    private const string Path = "/app/system/alerts";
    private static AlertKindDefinition PluginIssue => AlertKindCatalog.All["plugin.issue"];

    [Fact]
    public void A_plugin_authored_alert_is_attributed_to_its_instance_in_the_title()
    {
        var text = AlertDeliveryText.Compose(PluginIssue, "Hue Bridge", "Lights are unreachable");

        text.Title.Should().StartWith("Hue Bridge: ").And.EndWith(PluginIssue.DisplayName);
        text.Message.Should().Be("Lights are unreachable\n" + Path);
    }

    [Fact]
    public void An_instance_name_with_surrounding_whitespace_is_attributed_without_it() =>
        AlertDeliveryText.Compose(PluginIssue, "  Hue Bridge \t", "m").Title.Should().Be("Hue Bridge: " + PluginIssue.DisplayName);

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void A_plugin_alert_without_a_known_instance_name_is_titled_by_its_kind(string? name) =>
        AlertDeliveryText.Compose(PluginIssue, name, "m").Title.Should().Be(PluginIssue.DisplayName);

    [Fact]
    public void A_overlonginstance_name_is_cut_and_the_kind_stays_in_the_title()
    {
        var text = AlertDeliveryText.Compose(PluginIssue, new string('n', 500), "m");

        text.Title.Length.Should().Be(AlertDeliveryText.TitleLimit);
        text.Title.Should().EndWith(": " + PluginIssue.DisplayName);
    }

    [Fact]
    public void A_overlongmessage_is_cut_before_the_page_path_so_the_path_survives()
    {
        var overlong = new string('m', 10_000);

        var text = AlertDeliveryText.Compose(PluginIssue, "Hue", overlong);

        text.Message.Length.Should().Be(AlertDeliveryText.MessageLimit);
        text.Message.Should().EndWith("\n" + Path);
        text.Message.Should().StartWith(new string('m', 100));
    }

    [Fact]
    public void A_cut_never_splits_a_surrogate_pair()
    {
        var emoji = string.Concat(Enumerable.Repeat("\U0001F600", 3000));

        var text = AlertDeliveryText.Compose(PluginIssue, "Hue", emoji);

        text.Message.Should().EndWith("\n" + Path);
        var body = text.Message[..^(Path.Length + 1)];
        body.Length.Should().BeLessThanOrEqualTo(AlertDeliveryText.MessageLimit - Path.Length - 1);
        char.IsHighSurrogate(body[^1]).Should().BeFalse();
    }

    [Fact]
    public void Every_kind_yields_a_title_that_names_it_within_the_limit()
    {
        foreach (var kind in AlertKindCatalog.All.Values)
        {
            var title = AlertDeliveryText.Compose(kind, "Instance", "m").Title;

            title.Should().Contain(kind.DisplayName, kind.Code);
            title.Length.Should().BeLessThanOrEqualTo(AlertDeliveryText.TitleLimit, kind.Code);
        }
    }
}
