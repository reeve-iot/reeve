using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class ChannelRenumberMapReaderTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[null]")]
    public void Malformed_delta_payload_is_logged_and_skipped(string deltas)
    {
        var logger = Substitute.For<ILogger>();

        var result = ChannelRenumberMapReader.Read(deltas, Guid.NewGuid(), logger);

        result.Should().BeEmpty();
        logger.ReceivedWithAnyArgs().LogWarning(default!);
    }

    [Fact]
    public void Duplicate_channel_delta_key_is_logged_and_skipped()
    {
        var duplicate = new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking,
            "switch.channels", 2, 5);
        var deltas = JsonSerializer.Serialize(new[] { duplicate, duplicate }, CapabilityDescriptorSerialization.Options);
        var logger = Substitute.For<ILogger>();

        var result = ChannelRenumberMapReader.Read(deltas, Guid.NewGuid(), logger);

        result.Should().BeEmpty();
        logger.ReceivedWithAnyArgs().LogWarning(default!);
    }

    [Fact]
    public void Reads_every_distinct_channel_delta_key()
    {
        var deltas = JsonSerializer.Serialize(new[]
        {
            new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking,
                "switch.channels", 2, 5),
            new DescriptorDelta(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking,
                "scenecontroller.channels", 1, 3),
        }, CapabilityDescriptorSerialization.Options);

        var result = ChannelRenumberMapReader.Read(deltas, Guid.NewGuid(), null);

        result.Should().HaveCount(2);
        result[new ChannelRenumberKey("switch.channels", 2)].Should().Be(5);
        result[new ChannelRenumberKey("scenecontroller.channels", 1)].Should().Be(3);
    }

    [Fact]
    public void Only_a_removal_of_the_whole_button_list_counts_as_dropping_it()
    {
        string Deltas(params DescriptorDelta[] deltas) => JsonSerializer.Serialize(deltas, CapabilityDescriptorSerialization.Options);
        var list = DeviceTargetResolver.ButtonListKey;
        var removed = new DescriptorDelta(DescriptorDeltaKind.ChannelRemoved, DescriptorDeltaCategory.Breaking, list);
        var oneButton = removed with { OldNumber = 2 };
        var otherList = removed with { Key = "switch.channels" };

        ChannelRenumberMapReader.ButtonListDropped(Deltas(removed), Guid.NewGuid(), null).Should().BeTrue();
        ChannelRenumberMapReader.ButtonListDropped(Deltas(oneButton), Guid.NewGuid(), null).Should().BeFalse();
        ChannelRenumberMapReader.ButtonListDropped(Deltas(otherList), Guid.NewGuid(), null).Should().BeFalse();
        ChannelRenumberMapReader.ButtonListDropped(null, Guid.NewGuid(), null).Should().BeFalse();
        ChannelRenumberMapReader.ButtonListDropped("{}", Guid.NewGuid(), Substitute.For<ILogger>()).Should().BeFalse();
    }
}
