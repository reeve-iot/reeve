using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Catalogue;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Catalogue;

public sealed class NativePluginRefusalsTests
{
    [Fact]
    public void An_occurrence_reads_back_as_its_code_and_its_problem()
    {
        var occurrence = NativePluginRefusals.Occurrence(NativePluginRefusals.DeclarationMismatch, "It differs at factory.displayName.");

        NativePluginRefusals.CodeOf(occurrence).Should().Be(NativePluginRefusals.DeclarationMismatch);
        NativePluginRefusals.ProblemOf(occurrence).Should().Be("It differs at factory.displayName.");
    }

    [Theory]
    [InlineData("boom")]
    [InlineData("the declaration_mismatch: is quoted in the middle")]
    [InlineData("declaration_mismatch:no space")]
    [InlineData(": no code")]
    [InlineData("InvalidOperationException: boom")]
    public void A_text_that_is_not_an_occurrence_has_no_code_and_is_its_own_problem(string text)
    {
        NativePluginRefusals.CodeOf(text).Should().BeNull();
        NativePluginRefusals.ProblemOf(text).Should().Be(text);
    }
}
