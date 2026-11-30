using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Xunit;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class VacuumServiceAreaCatalogTests
{
    [Fact]
    public void Selected_areas_is_a_TokenSet_because_a_person_picks_several_rooms_at_once()
    {
        var descriptor = CanonicalCapabilityCatalog.Vacuum.Single(c => c.Key == "vacuum.selectedAreas");

        descriptor.Kind.Should().Be(CapabilityKind.TokenSet);
        descriptor.AllowedTokens.Should().BeNull(
            "the room list is per-device and arrives in the instance descriptor, never from a static catalog");
    }

    [Fact]
    public void The_area_underway_is_a_single_read_only_OpenEnum_not_a_second_set()
    {
        var descriptor = CanonicalCapabilityCatalog.Vacuum.Single(c => c.Key == "vacuum.currentArea");

        descriptor.Kind.Should().Be(CapabilityKind.OpenEnum);
    }
}
