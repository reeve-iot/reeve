using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PoolCallbackWireTests
{
    private static readonly Guid Process = Guid.NewGuid();

    private static readonly Guid Session = Guid.NewGuid();

    [Fact]
    public void A_request_round_trips_with_its_body_untouched_and_its_markup_unescaped()
    {
        var request = new PoolCallbackRequest("build-1", Process, Session, 4, PoolForwardRig.Json("{\"sdp\":\"a=<x>&'\"}"));

        var written = PoolCallbackWire.WriteRequest(request);
        var read = PoolCallbackWire.ReadRequest(written);

        written.Should().Contain("<x>&'");
        (read.Build, read.ProcessId, read.SessionId, read.Sequence).Should().Be(("build-1", Process, Session, 4L));
        read.Body.GetRawText().Should().Be("{\"sdp\":\"a=<x>&'\"}");
    }

    [Fact]
    public void A_request_with_a_member_the_wire_does_not_know_is_refused()
    {
        var written = PoolCallbackWire.WriteRequest(new PoolCallbackRequest("build-1", Process, Session, 1, PoolForwardRig.Json("{}")));
        var widened = written[..^1] + ",\"extra\":1}";

        var read = () => PoolCallbackWire.ReadRequest(widened);

        read.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("", 1, true)]
    [InlineData("build-1", 0, true)]
    [InlineData("build-1", -1, true)]
    [InlineData("build-1", 1, false)]
    public void A_request_that_names_no_build_or_no_sequence_or_no_session_is_refused(string build, long sequence, bool refused)
    {
        var written = PoolCallbackWire.WriteRequest(new PoolCallbackRequest(build, Process, Session, sequence, PoolForwardRig.Json("{}")));

        var read = () => PoolCallbackWire.ReadRequest(written);

        if (refused)
        {
            read.Should().Throw<JsonException>();
        }
        else
        {
            read.Should().NotThrow();
        }
    }

    [Fact]
    public void A_request_without_a_session_or_process_is_refused()
    {
        var noSession = PoolCallbackWire.WriteRequest(new PoolCallbackRequest("build-1", Process, Guid.Empty, 1, PoolForwardRig.Json("{}")));
        var noProcess = PoolCallbackWire.WriteRequest(new PoolCallbackRequest("build-1", Guid.Empty, Session, 1, PoolForwardRig.Json("{}")));

        var readNoSession = () => PoolCallbackWire.ReadRequest(noSession);
        var readNoProcess = () => PoolCallbackWire.ReadRequest(noProcess);

        readNoSession.Should().Throw<JsonException>();
        readNoProcess.Should().Throw<JsonException>();
    }

    [Fact]
    public void An_answer_round_trips_its_status_and_its_optional_body()
    {
        var read = PoolCallbackWire.ReadAnswer(PoolCallbackWire.WriteAnswer(new PoolCallbackAnswer(PoolCallbackStatus.Ok, "text")));
        var bare = PoolCallbackWire.ReadAnswer(PoolCallbackWire.Of(PoolCallbackStatus.Fenced));

        (read.Status, read.Body).Should().Be((PoolCallbackStatus.Ok, "text"));
        (bare.Status, bare.Body).Should().Be((PoolCallbackStatus.Fenced, null));
    }

    [Fact]
    public void An_answer_that_carries_a_plaintext_never_prints_it_and_still_prints_its_status()
    {
        var printed = new PoolCallbackAnswer(PoolCallbackStatus.Ok, "plain-value-of-a-secret").ToString();

        printed.Should().NotContain("plain-value-of-a-secret").And.Contain(PoolCallbackStatus.Ok);
    }
}
