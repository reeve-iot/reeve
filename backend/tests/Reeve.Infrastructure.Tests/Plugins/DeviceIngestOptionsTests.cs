using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DeviceIngestOptionsTests
{
    [Fact]
    public void The_defaults_are_valid()
    {
        new DeviceIngestOptions().QueueBudgetsAreValid().Should().BeTrue();
    }

    [Theory]
    [InlineData(1024, 768, true)]
    [InlineData(1024, 769, false)]
    [InlineData(1024, 1023, false)]
    [InlineData(1024, 1024, false)]
    public void An_item_overhead_must_leave_room_for_a_minimal_item(long sinkBudget, int overhead, bool valid)
    {
        var options = new DeviceIngestOptions
        {
            SinkQueueByteBudget = sinkBudget,
            ProcessQueueByteBudget = sinkBudget,
            QueueItemOverheadBytes = overhead,
        };

        options.QueueBudgetsAreValid().Should().Be(valid);
    }
}
