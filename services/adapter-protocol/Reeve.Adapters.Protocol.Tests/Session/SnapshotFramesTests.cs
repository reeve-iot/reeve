using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session;

public sealed class SnapshotFramesTests
{
    private static DiscoveredDeviceMessage Device(int i, int padding) =>
        new($"dev-{i}", "acme", Metadata: new Dictionary<string, object> { ["blob"] = new string('x', padding) });

    private static DeviceStateMessage State(int i) =>
        new($"dev-{i}", new Dictionary<string, object> { ["on"] = i % 2 == 0 });

    private static int Bytes(SessionEnvelope frame) => SessionProtocol.SerializeToUtf8Bytes(frame).Length;

    private static SnapshotPayload Payload(SessionEnvelope frame) => SessionProtocol.TryReadPayload<SnapshotPayload>(frame).Payload!;

    [Fact]
    public void A_snapshot_that_fits_stays_one_frame()
    {
        var frames = SessionProtocol.CreateSnapshotFrames(new SnapshotPayload([Device(1, 10)], [State(1)]));

        frames.Should().ContainSingle();
        Payload(frames[0]).Devices.Select(d => d.ExternalId).Should().Equal("dev-1");
        Payload(frames[0]).States.Select(s => s.ExternalId).Should().Equal("dev-1");
    }

    [Fact]
    public void An_empty_snapshot_is_still_sent_as_one_frame()
    {
        var frames = SessionProtocol.CreateSnapshotFrames(new SnapshotPayload([], []));

        frames.Should().ContainSingle().Which.Type.Should().Be(SessionFrameType.Snapshot);
    }

    [Fact]
    public void A_large_snapshot_splits_into_frames_under_the_cap_that_carry_every_entry_in_order()
    {
        var devices = Enumerable.Range(0, 40).Select(i => Device(i, 900)).ToList();
        var states = Enumerable.Range(0, 40).Select(State).ToList();
        const int cap = 8 * 1024;

        var frames = SessionProtocol.CreateSnapshotFrames(new SnapshotPayload(devices, states), cap);

        frames.Should().HaveCountGreaterThan(1);
        frames.Should().NotBeEmpty().And.OnlyContain(f => f.Type == SessionFrameType.Snapshot && Bytes(f) <= cap);
        frames.SelectMany(f => Payload(f).Devices).Select(d => d.ExternalId).Should().Equal(devices.Select(d => d.ExternalId));
        frames.SelectMany(f => Payload(f).States).Select(s => s.ExternalId).Should().Equal(states.Select(s => s.ExternalId));
        frames.Select(f => f.MessageId).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_frame_is_filled_up_to_exactly_the_cap()
    {
        var devices = new[] { Device(1, 100), Device(2, 100) };
        var exact = Bytes(SessionProtocol.CreateSnapshot(new SnapshotPayload(devices, [])));

        SessionProtocol.CreateSnapshotFrames(new SnapshotPayload(devices, []), exact).Should().ContainSingle();
        SessionProtocol.CreateSnapshotFrames(new SnapshotPayload(devices, []), exact - 1).Should().HaveCount(2);
    }

    [Fact]
    public void An_entry_that_cannot_fit_a_frame_alone_is_refused_by_position()
    {
        var snapshot = new SnapshotPayload([Device(0, 10), Device(1, 5000)], []);

        var act = () => SessionProtocol.CreateSnapshotFrames(snapshot, 4096);

        act.Should().Throw<SnapshotEntryTooLargeException>()
            .Which.Should().BeEquivalentTo(new { Section = "devices", Index = 1, MaxFrameBytes = 4096 });
    }
}
