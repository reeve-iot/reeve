using AwesomeAssertions;
using Reeve.Domain.Applications;

namespace Reeve.Domain.Tests.Applications;

public sealed class ApplicationTypeIdFormTests
{
    [Theory]
    [InlineData("matter-bridge")]
    [InlineData("a")]
    [InlineData("plugin-pool-2")]
    public void A_lower_case_id_with_single_hyphens_is_canonical(string typeId)
        => ApplicationTypeIdForm.IsCanonical(typeId).Should().BeTrue();

    [Theory]
    [InlineData("Matter-bridge")]
    [InlineData("matter--bridge")]
    [InlineData("-matter")]
    [InlineData("matter-")]
    [InlineData("")]
    public void Any_other_id_is_not(string typeId)
        => ApplicationTypeIdForm.IsCanonical(typeId).Should().BeFalse();

    [Fact]
    public void An_id_of_sixty_three_characters_is_canonical()
        => ApplicationTypeIdForm.IsCanonical(new string('a', 31) + "-" + new string('b', 31)).Should().BeTrue();

    [Fact]
    public void An_id_longer_than_sixty_three_characters_is_refused_even_when_its_hyphens_keep_the_letters_few()
    {
        var typeId = string.Join('-', Enumerable.Repeat("a", 40));

        var require = () => ApplicationTypeIdForm.Require(typeId, "typeId");

        require.Should().Throw<ArgumentException>().WithParameterName("typeId");
    }
}
