using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationWriteRefusalTests
{
    [Fact]
    public void Redis_out_of_memory_pauses_the_writer() =>
        ObservationSessionWriter.ClassifyWriteError(new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "OOM command not allowed when used memory > 'maxmemory'."))
            .Should().Be(ObservationWriteError.OutOfMemory);

    [Fact]
    public void An_aborted_transaction_names_no_cause_and_needs_a_probe() =>
        ObservationSessionWriter.ClassifyWriteError(new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "EXECABORT Transaction discarded because of previous errors."))
            .Should().Be(ObservationWriteError.AbortedTransaction);

    [Theory]
    [InlineData("NOPERM User has no permissions to run the 'xadd' command")]
    [InlineData("READONLY You can't write against a read only replica.")]
    [InlineData("MISCONF Redis is configured to save RDB snapshots, but it's currently unable to persist to disk.")]
    [InlineData("NOREPLICAS Not enough good replicas to write.")]
    [InlineData("ERR something else")]
    [InlineData("execabort lower case is not what Redis sends")]
    public void Other_server_errors_are_retried_without_pausing(string message) =>
        ObservationSessionWriter.ClassifyWriteError(new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, message)).Should().Be(ObservationWriteError.Transient);

    [Fact]
    public void Contention_corruption_and_connection_errors_are_retried_without_pausing()
    {
        ObservationSessionWriter.ClassifyWriteError(new ObservationStoreContentionException(Guid.NewGuid(), "append", 16))
            .Should().Be(ObservationWriteError.Transient);
        ObservationSessionWriter.ClassifyWriteError(new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "OOM lookalike", null, CommandStatus.Unknown))
            .Should().Be(ObservationWriteError.Transient);
        ObservationSessionWriter.ClassifyWriteError(new InvalidOperationException("EXECABORT lookalike"))
            .Should().Be(ObservationWriteError.Transient);
    }
}
