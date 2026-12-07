using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.PluginPackaging.Tests.Declarations;

public sealed class PluginFactoryRulesTests
{
    private static PluginFactoryDescriptor Factory(string[] permissions, string[] hosts) =>
        new("Acme Foo", "Acme Foo", PluginCategory.Input, [], [], permissions, [], hosts, false);

    [Fact]
    public void Hosts_with_http_outbound_pass()
    {
        PluginFactoryRules.ValidateDeclared("acme.foo", Factory([PluginPermissions.HttpOutbound], ["*.spotify.com"])).Should().BeEmpty();
    }

    [Theory]
    [InlineData(new string[0], new[] { "api.spotify.com" }, "http.outbound")]
    [InlineData(new[] { PluginPermissions.HttpOutbound }, new string[0], "RequestedHosts")]
    [InlineData(new[] { PluginPermissions.HttpOutbound }, new[] { "*", "api.spotify.com" }, "any-host")]
    [InlineData(new[] { PluginPermissions.HttpOutbound }, new[] { "a.com,b.com" }, "comma")]
    public void A_host_request_that_breaks_the_rules_is_refused(string[] permissions, string[] hosts, string expectedFragment)
    {
        PluginFactoryRules.ValidateDeclared("acme.foo", Factory(permissions, hosts)).Should().Contain(error => error.Contains(expectedFragment));
    }
}
