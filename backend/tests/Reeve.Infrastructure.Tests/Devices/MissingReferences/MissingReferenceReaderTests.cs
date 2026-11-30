using AwesomeAssertions;
using Reeve.Infrastructure.Devices.MissingReferences;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.MissingReferences;

public sealed class MissingReferenceReaderTests
{
    [Fact]
    public void A_helper_state_trigger_names_its_helper()
    {
        var helperId = Guid.NewGuid();

        MissingReferenceReader.ReadHelperId($$"""{"helperId":"{{helperId}}","toValue":"on"}""").Should().Be(helperId);
    }

    [Theory]
    [InlineData("""{"deviceId":"5f97fe3e-0000-0000-0000-000000000001"}""")]
    [InlineData("""{"helperId":"not-a-guid"}""")]
    [InlineData("""{"helperId":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData("{")]
    [InlineData(null)]
    public void Any_other_configuration_names_no_helper(string? json) =>
        MissingReferenceReader.ReadHelperId(json).Should().BeNull();
}
