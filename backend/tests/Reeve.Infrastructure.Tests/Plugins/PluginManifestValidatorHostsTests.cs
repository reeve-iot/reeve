using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManifestValidatorHostsTests
{
    private static IPluginFactory Factory(string[] perms, string[] hosts)
    {
        var f = Substitute.For<IPluginFactory>();
        f.PluginTypeId.Returns("acme.foo");
        f.DisplayName.Returns("Acme Foo");
        f.ConfigurationSchema.Returns(System.Array.Empty<PluginConfigField>());
        f.DiscoveryMatchers.Returns(System.Array.Empty<PluginDiscoveryMatcher>());
        f.RequestedPermissions.Returns(perms);
        f.RequestedDeviceTypes.Returns(System.Array.Empty<string>());
        f.RequestedHosts.Returns(hosts);
        return f;
    }

    [Fact] public void Valid_hosts_with_http_outbound_pass()
        => PluginManifestValidator.Validate(Factory(new[] { PluginPermissions.HttpOutbound }, new[] { "*.spotify.com" })).Should().BeEmpty();
    [Fact] public void Hosts_without_http_outbound_fail()
        => PluginManifestValidator.Validate(Factory(System.Array.Empty<string>(), new[] { "api.spotify.com" })).Should().Contain(e => e.Contains("http.outbound"));
    [Fact] public void Http_outbound_without_hosts_fails()
        => PluginManifestValidator.Validate(Factory(new[] { PluginPermissions.HttpOutbound }, System.Array.Empty<string>())).Should().Contain(e => e.Contains("RequestedHosts"));
    [Fact] public void Any_host_mixed_with_specifics_fails()
        => PluginManifestValidator.Validate(Factory(new[] { PluginPermissions.HttpOutbound }, new[] { "*", "api.spotify.com" })).Should().Contain(e => e.Contains("any-host"));
    [Fact] public void Comma_in_token_fails()
        => PluginManifestValidator.Validate(Factory(new[] { PluginPermissions.HttpOutbound }, new[] { "a.com,b.com" })).Should().Contain(e => e.Contains("comma"));
}
