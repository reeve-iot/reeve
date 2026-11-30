using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginMarketplaceTextQueryTests
{
    [Theory]
    [InlineData("Fri", "Fri:*")]
    [InlineData("fri", "fri:*")]
    [InlineData("  frigate  ", "frigate:*")]
    public void ToPrefixTsQuery_MakesASingleTermAPrefix(string input, string expected)
    {
        PluginMarketplaceTextQuery.ToPrefixTsQuery(input).Should().Be(expected);
    }

    [Fact]
    public void ToPrefixTsQuery_AndsEveryTerm()
    {
        PluginMarketplaceTextQuery.ToPrefixTsQuery("frigate nvr").Should().Be("frigate:* & nvr:*");
    }

    [Fact]
    public void ToPrefixTsQuery_SplitsOnPunctuationSoHyphenatedAndDottedNamesStillSearch()
    {
        PluginMarketplaceTextQuery.ToPrefixTsQuery("frigate-nvr").Should().Be("frigate:* & nvr:*");
        PluginMarketplaceTextQuery.ToPrefixTsQuery("org.example.frigate").Should().Be("org:* & example:* & frigate:*");
    }

    [Theory]
    [InlineData("frigate & !camera", "frigate:* & camera:*")]
    [InlineData("frigate:*|(", "frigate:*")]
    [InlineData("a'b", "a:* & b:*")]
    public void ToPrefixTsQuery_StripsQueryOperators(string input, string expected)
    {
        PluginMarketplaceTextQuery.ToPrefixTsQuery(input).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!!")]
    public void ToPrefixTsQuery_YieldsTheEmptyQueryWhenNothingIsSearchable(string? input)
    {
        PluginMarketplaceTextQuery.ToPrefixTsQuery(input).Should().BeEmpty();
    }
}
