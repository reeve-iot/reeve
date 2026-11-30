using AwesomeAssertions;
using Reeve.Application.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginTypeIdRouteShapeTests
{
    [Theory]
    [InlineData("acme/coordinator")]
    [InlineData("/acme.foo")]
    [InlineData("acme.foo/")]
    [InlineData("a/b/c")]
    [InlineData(" acme/coordinator ")]
    public void IsUnroutable_is_true_for_an_id_carrying_a_path_separator(string pluginTypeId)
    {
        PluginTypeIdRule.IsUnroutable(pluginTypeId).Should().BeTrue();
    }

    [Theory]
    [InlineData("acme?coordinator")]
    [InlineData("acme#coordinator")]
    [InlineData("acme%coordinator")]
    [InlineData("acme\\coordinator")]
    [InlineData("acme coordinator")]
    [InlineData("acme.foo")]
    [InlineData(null)]
    public void IsUnroutable_is_false_for_an_id_a_percent_encoded_segment_can_still_address(string? pluginTypeId)
    {
        PluginTypeIdRule.IsUnroutable(pluginTypeId).Should().BeFalse();
    }

    [Theory]
    [InlineData("core:widgets")]
    [InlineData("acme:thing")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData(" .. ")]
    public void ClaimsReservedStorageNamespace_is_true_for_an_id_that_could_reach_another_namespace(string pluginTypeId)
    {
        PluginTypeIdRule.ClaimsReservedStorageNamespace(pluginTypeId).Should().BeTrue();
    }

    [Theory]
    [InlineData("acme.foo")]
    [InlineData("reeve.zigbee2mqtt")]
    [InlineData("...")]
    [InlineData(null)]
    public void ClaimsReservedStorageNamespace_is_false_for_an_ordinary_id(string? pluginTypeId)
    {
        PluginTypeIdRule.ClaimsReservedStorageNamespace(pluginTypeId).Should().BeFalse();
    }
}
