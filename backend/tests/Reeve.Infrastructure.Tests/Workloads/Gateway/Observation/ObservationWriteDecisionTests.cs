using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationWriteDecisionTests
{
    private const string S = "0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("100-0", 0)]
    [InlineData("100-7", 1)]
    [InlineData("100-7", 5)]
    public void Appended_entries_continue_the_millisecond_of_the_last_id_whatever_the_clock_says(string last, int k)
    {
        var id = ObservationWrites.AppendId(StreamId.Parse(last), k);

        id.Milliseconds.Should().Be(StreamId.Parse(last).Milliseconds);
        id.Sequence.Should().Be(StreamId.Parse(last).Sequence + 1 + k);
        id.Should().BeLessThan(StreamId.Parse(last).NextMs(0), "a marker written after the read must be above every entry");
    }

    [Theory]
    [InlineData(true, false, "Applied")]
    [InlineData(true, true, "AppliedWithRefusedEntry")]
    [InlineData(false, false, "Refused")]
    [InlineData(false, true, "Refused")]
    public void A_write_counts_only_when_the_cursor_took_it(bool applied, bool entryRefused, string expected) =>
        ObservationWrites.Judge(applied, entryRefused).ToString().Should().Be(expected);

    [Fact]
    public void A_refused_write_is_explained_by_the_cursor_read_afterwards()
    {
        string[] listed = [$"w:{S}:n", "lastQ", "hwQ"];

        var other = ObservationWrites.Explain(Cursor(("s", "other")), S, listed);
        other.Status.Should().Be(ObservationWriteStatus.NotCurrent);
        other.Missing.Should().BeEmpty();
        ObservationWrites.Explain(new ObservationSnapshot([], [], 0), S, listed).Status.Should().Be(ObservationWriteStatus.NotCurrent);
        var closed = ObservationWrites.Explain(Cursor(("s", S), ("closed", "1")), S, listed);
        closed.Status.Should().Be(ObservationWriteStatus.Closed);
        closed.Missing.Should().BeEmpty("a closed session is explained by its close, not by what it lacks");

        var (status, missing) = ObservationWrites.Explain(Cursor(("s", S), ("closed", "0"), ("lastQ", "1"), ($"w:{S}:other", "1")), S, listed);

        status.Should().Be(ObservationWriteStatus.Closed);
        missing.Should().Equal($"w:{S}:n", "hwQ");
    }

    [Fact]
    public void A_cursor_names_the_permission_it_holds_for_a_session()
    {
        var cursor = Cursor(("s", S), ($"w:{S}:abc", "1"), ("w:other:zzz", "1"));

        cursor.Nonce(S).Should().Be("abc");
        cursor.Nonce("missing").Should().BeNull();
    }

    [Fact]
    public void A_write_that_may_have_reached_Redis_is_ambiguous_one_the_server_answered_is_not()
    {
        ObservationSessionWriter.IsAmbiguousWrite(new TimeoutException()).Should().BeTrue();
        ObservationSessionWriter.IsAmbiguousWrite(new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "dead", null, CommandStatus.Unknown)).Should().BeTrue();
        ObservationSessionWriter.IsAmbiguousWrite(new RedisTimeoutException(CommandFlags.None, "slow", CommandStatus.WaitingToBeSent)).Should().BeTrue();
        ObservationSessionWriter.IsAmbiguousWrite(new OperationCanceledException()).Should().BeTrue();
        ObservationSessionWriter.IsAmbiguousWrite(new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "EXECABORT")).Should().BeFalse();
        ObservationSessionWriter.IsAmbiguousWrite(new ObservationStoreCorruptionException(Guid.NewGuid(), "append", "x", committed: true, null))
            .Should().BeFalse();
    }

    private static ObservationSnapshot Cursor(params (string Field, string Value)[] fields) =>
        new(fields.ToDictionary(f => f.Field, f => f.Value), [], 0);
}
