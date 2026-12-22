using AwesomeAssertions;
using Reeve.Api.Diagnostics;
using Reeve.Api.Logging;
using Reeve.Application.ReplicaStatus;
using Reeve.Tests.Shared;

namespace Reeve.Api.Tests.Diagnostics;

public sealed class ReplicaLogsHandlerTests
{
    [Fact]
    public async Task The_newest_lines_are_answered_in_the_name_of_this_replica_and_the_cut_is_told()
    {
        var buffer = new StartupLogBuffer();
        foreach (var message in new[] { "one", "two", "three" })
        {
            buffer.Append(new StartupLogEntry(DateTimeOffset.UnixEpoch, "Information", message, null));
        }

        var answer = await new ReplicaLogsHandler(new FakeBackendReplicas("reeve-1"), buffer)
            .HandleAsync(new ReadReplicaLogs(2), CancellationToken.None);

        answer.ReplicaId.Should().Be("reeve-1");
        answer.Lines.Select(line => line.Message).Should().Equal("two", "three");
        answer.Truncated.Should().BeTrue();
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(10_000, 500)]
    public async Task A_request_is_held_to_between_no_and_500_lines(int asked, int answered)
    {
        var buffer = new StartupLogBuffer(600);
        for (var index = 0; index < 600; index++)
        {
            buffer.Append(new StartupLogEntry(DateTimeOffset.UnixEpoch, "Information", "line", null));
        }

        var answer = await new ReplicaLogsHandler(new FakeBackendReplicas(), buffer)
            .HandleAsync(new ReadReplicaLogs(asked), CancellationToken.None);

        answer.Lines.Should().HaveCount(answered);
    }
}
