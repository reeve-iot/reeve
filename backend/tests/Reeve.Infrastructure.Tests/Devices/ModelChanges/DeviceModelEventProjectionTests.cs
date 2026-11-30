using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceModelEventProjectionTests
{
    [Fact]
    public void A_stored_event_yields_its_deltas_and_its_renumber_map()
    {
        var deltas = new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking, "switch", 2, 5),
            new DescriptorDelta(DescriptorDeltaKind.ChannelIdentityChanged, DescriptorDeltaCategory.Breaking, "switch", 3),
            new DescriptorDelta(DescriptorDeltaKind.ChannelAdded, DescriptorDeltaCategory.Additive, "switch", null, 7),
        };

        var read = EfDeviceModelEventQuery.Project(Event(JsonSerializer.Serialize(deltas, CapabilityDescriptorSerialization.Options)), null);

        read.Deltas.Should().HaveCount(3);
        read.RenumberMap.Should().BeEquivalentTo(new Dictionary<ChannelRenumberKey, int?>
        {
            [new ChannelRenumberKey("switch", 2)] = 5,
            [new ChannelRenumberKey("switch", 3)] = null,
        });
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    public void An_event_whose_stored_deltas_are_unreadable_is_still_listed_without_them(string stored)
    {
        var logger = Substitute.For<ILogger>();

        var read = EfDeviceModelEventQuery.Project(Event(stored), logger);

        read.Event.Origin.Should().Be("discovery");
        read.Deltas.Should().BeEmpty();
        read.RenumberMap.Should().BeEmpty();
    }

    private static DeviceModelEvent Event(string deltas) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "discovery",
        "Breaking", null, null, deltas, DateTimeOffset.UnixEpoch);
}
