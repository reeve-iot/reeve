using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginConfigRequiredFieldsTests
{
    private const string DefaultUrl = "https://default.test/hook";

    private static readonly PluginConfigField Required =
        new("webhookUrl", "Webhook URL", PluginConfigFieldType.Text, true, false, null, null);

    private static readonly PluginConfigField RequiredWithDefault =
        new("webhookUrl", "Webhook URL", PluginConfigFieldType.Text, true, false, DefaultUrl, null);

    private static readonly PluginConfigField OptionalWithDefault =
        new("webhookUrl", "Webhook URL", PluginConfigFieldType.Text, false, false, DefaultUrl, null);

    private static readonly IReadOnlySet<string> NoHostFields = PluginConfigHostFields.ReadBy([]);

    private static Dictionary<string, string> Config(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    [Fact]
    public void A_required_field_absent_from_the_config_is_missing() =>
        PluginConfigRequiredFields.Missing([Required], Config()).Should().Equal("webhookUrl");

    [Fact]
    public void A_blank_value_counts_as_missing() =>
        PluginConfigRequiredFields.Missing([Required], Config(("webhookUrl", "  "))).Should().Equal("webhookUrl");

    [Fact]
    public void A_null_config_misses_every_required_field() =>
        PluginConfigRequiredFields.Missing([Required], null).Should().Equal("webhookUrl");

    [Fact]
    public void An_optional_field_is_never_missing() =>
        PluginConfigRequiredFields.Missing([OptionalWithDefault], Config()).Should().BeEmpty();

    [Fact]
    public void A_set_required_field_is_not_missing() =>
        PluginConfigRequiredFields.Missing([Required], Config(("webhookUrl", "https://mine.test"))).Should().BeEmpty();

    [Fact]
    public void A_required_field_left_out_is_set_to_its_declared_default()
    {
        var filled = PluginConfigRequiredFields.WithDeclaredDefaults(
            [RequiredWithDefault], Config(), blankIsMissing: false, NoHostFields);

        filled.Should().ContainKey("webhookUrl").WhoseValue.Should().Be(DefaultUrl);
    }

    [Fact]
    public void A_blank_value_is_replaced_by_the_default_only_when_blank_is_missing()
    {
        var config = Config(("webhookUrl", "  "));

        PluginConfigRequiredFields.WithDeclaredDefaults([RequiredWithDefault], config, blankIsMissing: true, NoHostFields)["webhookUrl"]
            .Should().Be(DefaultUrl);
        PluginConfigRequiredFields.WithDeclaredDefaults([RequiredWithDefault], config, blankIsMissing: false, NoHostFields)["webhookUrl"]
            .Should().Be("  ");
    }

    [Fact]
    public void A_set_value_is_kept_over_the_default() =>
        PluginConfigRequiredFields.WithDeclaredDefaults(
                [RequiredWithDefault], Config(("webhookUrl", "https://mine.test")), blankIsMissing: true, NoHostFields)["webhookUrl"]
            .Should().Be("https://mine.test");

    [Fact]
    public void A_required_field_without_a_default_is_left_out() =>
        PluginConfigRequiredFields.WithDeclaredDefaults([Required], Config(), blankIsMissing: true, NoHostFields)
            .Should().NotContainKey("webhookUrl");

    [Fact]
    public void An_optional_field_is_not_filled() =>
        PluginConfigRequiredFields.WithDeclaredDefaults([OptionalWithDefault], Config(), blankIsMissing: true, NoHostFields)
            .Should().NotContainKey("webhookUrl");

    [Fact]
    public void The_input_configuration_is_not_modified()
    {
        var config = Config();

        PluginConfigRequiredFields.WithDeclaredDefaults([RequiredWithDefault], config, blankIsMissing: true, NoHostFields)
            .Should().ContainKey("webhookUrl");
        config.Should().NotContainKey("webhookUrl");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_required_field_a_config_host_token_reads_never_takes_the_declared_default(bool blankIsMissing)
    {
        var filled = PluginConfigRequiredFields.WithDeclaredDefaults([RequiredWithDefault], Config(), blankIsMissing,
            PluginConfigHostFields.ReadBy(["config:WEBHOOKURL:url"]));

        filled.Should().NotContainKey("webhookUrl");
        PluginConfigRequiredFields.Missing([RequiredWithDefault], filled).Should().Equal("webhookUrl");
    }
}
