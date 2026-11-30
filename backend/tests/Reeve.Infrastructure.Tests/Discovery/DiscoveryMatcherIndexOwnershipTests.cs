using AwesomeAssertions;
using Reeve.Infrastructure.Discovery.Matchers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryMatcherIndexOwnershipTests
{
    [Fact]
    public void A_typed_matcher_belongs_to_its_plugin_type_whatever_the_case()
    {
        var index = new DiscoveryMatcherIndex(
            [new DiscoveryMatcher("com.example.a", "mdns", new Dictionary<string, string> { ["k"] = "v" }, null)]);

        index.HasMatchersFor("COM.EXAMPLE.A").Should().BeTrue();
        index.HasMatchersFor("com.example.b").Should().BeFalse();
    }

    [Fact]
    public void A_typeless_matcher_belongs_to_its_plugin_type()
    {
        var index = new DiscoveryMatcherIndex(
            [new DiscoveryMatcher("com.example.a", Type: null, new Dictionary<string, string> { ["k"] = "v" }, null)]);

        index.HasMatchersFor("com.example.a").Should().BeTrue();
    }
}
