using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using AwesomeAssertions;

namespace Reeve.Application.Tests;

public sealed class LogicalDeviceDtoTests
{
    [Fact]
    public void LogicalDeviceDto_ValueEquality()
    {
        var id = Guid.NewGuid();
        var updatedAt = DateTimeOffset.UtcNow;
        var dto1 = new LogicalDeviceDto(id, "Light", "Living Room Light", null, FailoverPolicy.PreferPrimary, null, [], updatedAt);
        var dto2 = new LogicalDeviceDto(id, "Light", "Living Room Light", null, FailoverPolicy.PreferPrimary, null, [], updatedAt);

        dto1.Should().Be(dto2);
    }

    [Fact]
    public void DeviceSourceDto_ValueEquality()
    {
        var id = Guid.NewGuid();
        var lastSeen = DateTimeOffset.UtcNow;
        var dto1 = new DeviceSourceDto(id, Guid.NewGuid(), null, null, "ext-1", "Light", "1.0", SourceHealth.Online, lastSeen, 0, []);
        var dto2 = dto1 with { };

        dto1.Should().Be(dto2);
    }

    [Fact]
    public void DeviceCapabilityDto_ValueEquality()
    {
        var dto1 = new DeviceCapabilityDto("on_off", "On/Off", true);
        var dto2 = new DeviceCapabilityDto("on_off", "On/Off", true);

        dto1.Should().Be(dto2);
    }

    [Fact]
    public void MergeSuggestionDto_ValueEquality()
    {
        var id = Guid.NewGuid();
        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        var dto1 = new MergeSuggestionDto(id, leftId, rightId, MergeMatchKind.Ieee, "0x123", false);
        var dto2 = new MergeSuggestionDto(id, leftId, rightId, MergeMatchKind.Ieee, "0x123", false);

        dto1.Should().Be(dto2);
    }

    [Fact]
    public void DetachedLogicalDeviceDto_ValueEquality()
    {
        var newId = Guid.NewGuid();
        var oldId = Guid.NewGuid();
        var dto1 = new DetachedLogicalDeviceDto(newId, oldId);
        var dto2 = new DetachedLogicalDeviceDto(newId, oldId);

        dto1.Should().Be(dto2);
    }

    [Fact]
    public void LogicalDeviceListFilter_ValueEquality()
    {
        var dto1 = new LogicalDeviceListFilter(null, "Light", "Search", 1, 10);
        var dto2 = new LogicalDeviceListFilter(null, "Light", "Search", 1, 10);

        dto1.Should().Be(dto2);
    }

    [Fact]
    public void PagedResult_CalculatesTotalPages()
    {
        var result = new PagedResult<string>([], 10, 0, 3);
        result.TotalPages.Should().Be(4);

        var result2 = new PagedResult<string>([], 10, 0, 10);
        result2.TotalPages.Should().Be(1);

        var result3 = new PagedResult<string>([], 0, 0, 10);
        result3.TotalPages.Should().Be(0);
    }
}
