using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationReaderReadPlanTests
{
    private static readonly Guid Session = Guid.NewGuid();
    private static readonly StreamId Open = new(10, 0);
    private static readonly StreamId End = new(20, 0);

    [Fact]
    public void An_unchanged_cursor_in_the_same_generation_needs_no_stream_read() =>
        Request(Cursor(), End).SkipRead.Should().BeTrue();

    [Fact]
    public void An_advanced_cursor_needs_a_stream_read() =>
        Request(Cursor(lastId: new StreamId(21, 0)), End).SkipRead.Should().BeFalse();

    [Fact]
    public void An_equal_last_id_in_a_new_generation_needs_a_stream_read()
    {
        var previous = Cursor();
        var changed = Cursor(generation: 2);

        ObservationInstanceReader.CanSkipStreamRead(previous, changed, End).Should().BeFalse();
        Request(changed, End).SkipRead.Should().BeFalse();
    }

    [Fact]
    public void An_equal_last_id_for_a_different_owner_needs_a_stream_read()
    {
        var previous = Cursor();
        var changed = Cursor(sessionId: Guid.NewGuid());

        ObservationInstanceReader.CanSkipStreamRead(previous, changed, End).Should().BeFalse();
    }

    [Fact]
    public void An_equal_last_id_for_a_different_open_id_needs_a_stream_read()
    {
        var previous = Cursor();
        var changed = Cursor(openId: new StreamId(11, 0));

        ObservationInstanceReader.CanSkipStreamRead(previous, changed, End).Should().BeFalse();
    }

    [Fact]
    public void A_new_cursor_cannot_be_used_as_its_own_previous_cursor()
    {
        ObservationInstanceReader.CanSkipStreamRead(null, Cursor(), End).Should().BeFalse();
    }

    [Fact]
    public void A_last_id_under_which_a_read_came_back_empty_is_skipped_only_while_nothing_else_changed()
    {
        var fence = new StreamId(30, 0);
        var caughtUp = (fence, End);

        ObservationInstanceReader.CanSkipStreamRead(Cursor(), Cursor(lastId: fence), End, caughtUp).Should().BeTrue();
        ObservationInstanceReader.CanSkipStreamRead(Cursor(), Cursor(lastId: fence), End).Should().BeFalse();
        ObservationInstanceReader.CanSkipStreamRead(Cursor(), Cursor(lastId: new StreamId(30, 1)), End, caughtUp).Should().BeFalse();
        ObservationInstanceReader.CanSkipStreamRead(Cursor(), Cursor(lastId: fence), new StreamId(15, 0), caughtUp).Should().BeFalse();
        ObservationInstanceReader.CanSkipStreamRead(Cursor(), Cursor(lastId: fence, generation: 2), End, caughtUp).Should().BeFalse();
    }

    private static ObservationReadRequest Request(ObservationCursor current, StreamId position) =>
        new(Guid.NewGuid(), position, 10,
            ObservationInstanceReader.CanSkipStreamRead(Cursor(), current, position));

    private static ObservationCursor Cursor(Guid? sessionId = null, long generation = 1, StreamId? lastId = null,
        StreamId? openId = null) =>
        new(sessionId ?? Session, generation, openId ?? Open, lastId ?? End, 0, 0, DateTimeOffset.UnixEpoch,
            false, null, null, string.Empty, string.Empty, null, string.Empty, 1, "", 0);
}
