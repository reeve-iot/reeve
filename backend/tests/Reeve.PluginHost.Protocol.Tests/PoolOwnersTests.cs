using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolOwnersTests
{
    [Fact]
    public void A_work_owner_extends_the_type_owner_so_that_it_is_a_place_of_its_own()
    {
        var work = PoolOwners.TypeWork("Spotify.Plugin", "blocks");

        work.Should().StartWith(PoolOwners.Type("Spotify.Plugin") + "/");
        work.Should().NotBe(PoolOwners.Type("Spotify.Plugin"));
        PoolOwners.TypeWork("spotify.plugin", "blocks").Should().Be(work);
        PoolOwners.TypeWork("spotify.plugin", "triggers").Should().NotBe(work);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Blocks")]
    [InlineData("block s")]
    [InlineData("blocks1")]
    [InlineData("a/b")]
    public void A_work_name_that_is_not_lowercase_letters_and_hyphens_is_refused(string work)
    {
        var owner = () => PoolOwners.TypeWork("spotify.plugin", work);

        owner.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_work_name_with_hyphens_is_accepted()
    {
        PoolOwners.TypeWork("spotify.plugin", "block-execution").Should().EndWith("/block-execution");
    }
}
