using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ReservedPluginTypeIdTests
{
    [Theory]
    [InlineData("types")]
    [InlineData("instances")]
    [InlineData("repositories")]
    [InlineData("marketplace")]
    [InlineData("config-flow")]
    [InlineData("oauth")]
    [InlineData("diagnostics")]
    [InlineData("system")]
    [InlineData("System")]
    [InlineData("OAuth")]
    [InlineData("Repositories")]
    public void Reserved_type_ids_are_rejected(string pluginTypeId)
    {
        PluginRepositoryService.IsReservedPluginTypeId(pluginTypeId).Should().BeTrue(
            $"'{pluginTypeId}' is an api/plugins route segment or the platform's own plugin type id");
    }

    [Theory]
    [InlineData("acme.endpoint")]
    [InlineData("reeve.example.notification-webhook")]
    [InlineData("instances-extra")]
    [InlineData("my-oauth-helper")]
    public void Normal_plugin_type_ids_are_allowed(string pluginTypeId)
    {
        PluginRepositoryService.IsReservedPluginTypeId(pluginTypeId).Should().BeFalse();
    }
}
