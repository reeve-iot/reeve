using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session;

public class MessageDeduplicatorTests
{
    [Fact]
    public void FirstSight_IsAccepted()
    {
        var dedup = new MessageDeduplicator();
        var id = Guid.NewGuid().ToString();

        dedup.TrySee(id).Should().BeTrue();
    }

    [Fact]
    public void RepeatedMessageId_IsDropped()
    {
        var dedup = new MessageDeduplicator();
        var id = Guid.NewGuid().ToString();

        dedup.TrySee(id).Should().BeTrue();
        dedup.TrySee(id).Should().BeFalse();
        dedup.TrySee(id).Should().BeFalse();
    }

    [Fact]
    public void DistinctMessageIds_AreAllAccepted()
    {
        var dedup = new MessageDeduplicator();

        for (var i = 0; i < 100; i++)
        {
            dedup.TrySee(Guid.NewGuid().ToString()).Should().BeTrue();
        }
    }

    [Fact]
    public void HasSeen_ReflectsWhetherIdWasObserved_WithoutRecording()
    {
        var dedup = new MessageDeduplicator();
        var id = Guid.NewGuid().ToString();

        dedup.HasSeen(id).Should().BeFalse();
        dedup.TrySee(id);
        dedup.HasSeen(id).Should().BeTrue();
    }

    [Fact]
    public void Capacity_IsBounded_OldestEntriesEvictedButRecentRepeatsStillDeduped()
    {
        var dedup = new MessageDeduplicator(capacity: 4);

        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString()).ToArray();
        foreach (var id in ids)
        {
            dedup.TrySee(id).Should().BeTrue();
        }

        foreach (var id in ids)
        {
            dedup.TrySee(id).Should().BeFalse();
        }

        var oldest = ids[0];
        var extra = Guid.NewGuid().ToString();
        dedup.TrySee(extra).Should().BeTrue();
        dedup.HasSeen(oldest).Should().BeFalse();
        dedup.HasSeen(extra).Should().BeTrue();
    }

    [Fact]
    public void IsThreadSafe_ForConcurrentSightsOfDistinctIds()
    {
        var dedup = new MessageDeduplicator(capacity: 10_000);
        var ids = Enumerable.Range(0, 2_000).Select(_ => Guid.NewGuid().ToString()).ToArray();

        var accepted = 0;
        Parallel.ForEach(ids, id =>
        {
            if (dedup.TrySee(id)) Interlocked.Increment(ref accepted);
        });

        accepted.Should().Be(ids.Length);
    }
}
