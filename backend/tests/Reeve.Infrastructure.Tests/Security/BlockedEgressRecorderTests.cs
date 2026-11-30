using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class BlockedEgressRecorderTests
{
    private static BlockedEgressRecorder CreateRecorder(int capacity) =>
        new(Options.Create(new EgressLogOptions { ChannelCapacity = capacity }));

    private static BlockedEgressSignal Signal(string host = "evil.example") =>
        new(host, 443, "https", "10.0.0.1", "BlockedPrivateIp", "core:webhook", null, null, null, null);

    [Fact]
    public void Record_never_blocks_and_never_throws_even_far_past_capacity()
    {
        var recorder = CreateRecorder(capacity: 4);

        var act = () =>
        {
            for (var i = 0; i < 10_000; i++)
            {
                recorder.Record(Signal());
            }
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void Over_capacity_drops_oldest_and_increments_the_drop_count()
    {
        var recorder = CreateRecorder(capacity: 2);

        for (var i = 0; i < 5; i++)
        {
            recorder.Record(Signal());
        }

        recorder.DroppedCount.Should().Be(3);
        recorder.Reader.Count.Should().Be(2);
    }
}
