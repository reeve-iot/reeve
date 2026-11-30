using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeButtonPressDedupTests
{
    private const string Occurrence = "event:aa|ButtonSingleClick|sha:1";
    private const string Payload = FireDedupKey.PayloadNamed + "event:aa|ButtonSingleClick|sha:2";
    private static readonly Guid Local = Guid.Empty;
    private static readonly Guid PeerA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid PeerB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private readonly FakeTimeProvider time = new();

    private MatterBridgeButtonPressDedup Create() => new(time);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_second_copy_of_an_occurrence_key_is_dropped_in_either_arrival_order(bool localFirst)
    {
        var dedup = Create();
        var (first, second) = localFirst ? (Local, PeerA) : (PeerA, Local);

        dedup.Admit(Occurrence, first).Should().BeTrue();
        dedup.Admit(Occurrence, second).Should().BeFalse();
    }

    [Fact]
    public void A_repeat_of_an_occurrence_key_from_the_same_origin_is_dropped_too()
    {
        var dedup = Create();

        dedup.Admit(Occurrence, PeerA).Should().BeTrue();
        dedup.Admit(Occurrence, PeerA).Should().BeFalse();
    }

    [Fact]
    public void Two_presses_with_different_observed_times_are_both_admitted()
    {
        var dedup = Create();

        dedup.Admit("event:aa|ButtonSingleClick|sha:T1", Local).Should().BeTrue();
        dedup.Admit("event:aa|ButtonSingleClick|sha:T2", Local).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_payload_named_key_from_another_origin_is_dropped_in_either_arrival_order(bool localFirst)
    {
        var dedup = Create();
        var (first, second) = localFirst ? (Local, PeerA) : (PeerA, Local);

        dedup.Admit(Payload, first).Should().BeTrue();
        dedup.Admit(Payload, second).Should().BeFalse();
    }

    [Fact]
    public void A_payload_named_key_repeated_by_the_holding_origin_is_a_genuine_repeat_that_renews_the_window()
    {
        var dedup = Create();
        dedup.Admit(Payload, Local).Should().BeTrue();

        time.Advance(MatterBridgeButtonPressDedup.Window - TimeSpan.FromSeconds(1));
        dedup.Admit(Payload, Local).Should().BeTrue("the holding origin's repeat is admitted");
        time.Advance(MatterBridgeButtonPressDedup.Window - TimeSpan.FromSeconds(1));

        dedup.Admit(Payload, PeerA).Should().BeFalse("the repeat renewed the window, so the other origin is still a duplicate");
    }

    [Fact]
    public void Two_identical_genuine_presses_seen_by_one_origin_are_both_admitted_while_its_copies_from_a_peer_are_not()
    {
        var dedup = Create();

        dedup.Admit(Payload, PeerA).Should().BeTrue();
        dedup.Admit(Payload, Local).Should().BeFalse();
        dedup.Admit(Payload, PeerA).Should().BeTrue();
        dedup.Admit(Payload, Local).Should().BeFalse();
    }

    [Fact]
    public void A_payload_named_key_from_another_origin_is_admitted_once_the_window_has_passed()
    {
        var dedup = Create();
        dedup.Admit(Payload, PeerA).Should().BeTrue();

        time.Advance(MatterBridgeButtonPressDedup.Window + TimeSpan.FromMilliseconds(1));

        dedup.Admit(Payload, PeerB).Should().BeTrue();
    }

    [Fact]
    public void An_occurrence_key_is_admitted_again_once_the_window_has_passed()
    {
        var dedup = Create();
        dedup.Admit(Occurrence, Local).Should().BeTrue();

        time.Advance(MatterBridgeButtonPressDedup.Window + TimeSpan.FromMilliseconds(1));

        dedup.Admit(Occurrence, Local).Should().BeTrue();
    }

    [Fact]
    public void Different_keys_do_not_affect_each_other()
    {
        var dedup = Create();

        dedup.Admit(Occurrence, Local).Should().BeTrue();
        dedup.Admit(Payload, PeerA).Should().BeTrue();
        dedup.Admit(Occurrence, PeerA).Should().BeFalse();
        dedup.Admit(Payload, Local).Should().BeFalse();
    }

    [Fact]
    public void Concurrent_copies_of_one_occurrence_admit_exactly_one()
    {
        var dedup = Create();
        var admitted = 0;
        using var start = new ManualResetEventSlim();
        var threads = Enumerable.Range(0, 8).Select(i => new Thread(() =>
        {
            start.Wait();
            for (var round = 0; round < 200; round++)
                if (dedup.Admit($"event:round{round}", i % 2 == 0 ? Local : PeerA)) Interlocked.Increment(ref admitted);
        })).ToArray();
        foreach (var thread in threads) thread.Start();
        start.Set();
        foreach (var thread in threads) thread.Join();

        admitted.Should().Be(200, "each of the 200 occurrences is admitted by exactly one of the eight racing callers");
    }

    [Fact]
    public void Expired_entries_are_pruned_so_the_map_holds_only_the_window()
    {
        var dedup = Create();
        for (var i = 0; i < 100; i++) dedup.Admit($"event:{i}", Local);
        dedup.TrackedKeys.Should().Be(100);

        time.Advance(MatterBridgeButtonPressDedup.Window + TimeSpan.FromSeconds(1));
        dedup.Admit("event:fresh", Local);

        dedup.TrackedKeys.Should().Be(1);
    }
}
