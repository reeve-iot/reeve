using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Xunit;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class CapabilityKindOrdinalsTests
{
    [Fact]
    public void The_kind_set_is_append_only_so_ordinals_already_written_keep_decoding()
    {
        var byOrdinal = Enum.GetValues<CapabilityKind>().ToDictionary(kind => (int)kind, kind => kind.ToString());

        byOrdinal.Should().Equal(new Dictionary<int, string>
        {
            [0] = nameof(CapabilityKind.Toggle),
            [1] = nameof(CapabilityKind.Enum),
            [2] = nameof(CapabilityKind.Number),
            [3] = nameof(CapabilityKind.Text),
            [4] = nameof(CapabilityKind.Color),
            [5] = nameof(CapabilityKind.Channel),
            [6] = nameof(CapabilityKind.OpenEnum),
            [7] = "TokenSet",
        });
    }
}
