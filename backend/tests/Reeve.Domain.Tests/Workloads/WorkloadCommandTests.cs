using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests.Workloads;

public sealed class WorkloadCommandTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = Guid.NewGuid();

    private static WorkloadCommand New(string kind = "turnOn", string? payload = "{}")
        => WorkloadCommand.Create(Guid.NewGuid(), Instance, kind, Guid.NewGuid(), payload, Now);

    [Fact]
    public void Create_starts_pending_with_no_response()
    {
        var cmd = New();

        cmd.State.Should().Be(WorkloadCommandState.Pending);
        cmd.InstanceId.Should().Be(Instance);
        cmd.Kind.Should().Be("turnOn");
        cmd.RespondedAtUtc.Should().BeNull();
        cmd.ResponseJson.Should().BeNull();
        cmd.Error.Should().BeNull();
        cmd.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public void Create_rejects_empty_ids_and_blank_kind()
    {
        var act1 = () => WorkloadCommand.Create(Guid.Empty, Instance, "k", Guid.NewGuid(), null, Now);
        var act2 = () => WorkloadCommand.Create(Guid.NewGuid(), Guid.Empty, "k", Guid.NewGuid(), null, Now);
        var act3 = () => WorkloadCommand.Create(Guid.NewGuid(), Instance, "  ", Guid.NewGuid(), null, Now);
        var act4 = () => WorkloadCommand.Create(Guid.NewGuid(), Instance, "k", Guid.Empty, null, Now);

        act1.Should().Throw<ArgumentException>().WithParameterName("id");
        act2.Should().Throw<ArgumentException>().WithParameterName("instanceId");
        act3.Should().Throw<ArgumentException>().WithParameterName("kind");
        act4.Should().Throw<ArgumentException>().WithParameterName("correlationId");
    }

    [Fact]
    public void MarkDelivered_advances_pending_to_delivered_and_is_idempotent()
    {
        var cmd = New();

        cmd.MarkDelivered();
        cmd.State.Should().Be(WorkloadCommandState.Delivered);
        cmd.IsCompleted.Should().BeFalse();

        cmd.MarkDelivered();
        cmd.State.Should().Be(WorkloadCommandState.Delivered);
    }

    [Fact]
    public void CompleteWithResponse_success_records_payload_and_completes()
    {
        var cmd = New();

        cmd.CompleteWithResponse(success: true, responseJson: "{\"ok\":true}", error: null, respondedAtUtc: Now.AddSeconds(1));

        cmd.State.Should().Be(WorkloadCommandState.Succeeded);
        cmd.ResponseJson.Should().Be("{\"ok\":true}");
        cmd.Error.Should().BeNull();
        cmd.RespondedAtUtc.Should().Be(Now.AddSeconds(1));
        cmd.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void CompleteWithResponse_failure_records_error_AND_keeps_the_typed_payload()
    {
        var cmd = New();

        cmd.CompleteWithResponse(
            success: false,
            responseJson: "{\"success\":false,\"imStatus\":1538,\"clusterStatus\":2}",
            error: "IM Error 0x00000602: Cluster-specific error: 0x02",
            respondedAtUtc: Now.AddSeconds(1));

        cmd.State.Should().Be(WorkloadCommandState.Failed);
        cmd.ResponseJson.Should().Be("{\"success\":false,\"imStatus\":1538,\"clusterStatus\":2}");
        cmd.Error.Should().Be("IM Error 0x00000602: Cluster-specific error: 0x02");
    }

    [Fact]
    public void Terminal_write_wins_a_duplicate_response_is_ignored()
    {
        var cmd = New();

        cmd.CompleteWithResponse(success: true, responseJson: "first", error: null, respondedAtUtc: Now.AddSeconds(1));
        cmd.CompleteWithResponse(success: false, responseJson: null, error: "late failure", respondedAtUtc: Now.AddSeconds(2));

        cmd.State.Should().Be(WorkloadCommandState.Succeeded);
        cmd.ResponseJson.Should().Be("first");
        cmd.RespondedAtUtc.Should().Be(Now.AddSeconds(1));
    }

    [Fact]
    public void TimeOut_completes_a_pending_row_but_not_a_completed_one()
    {
        var timedOut = New();
        timedOut.TimeOut(Now.AddSeconds(5));
        timedOut.State.Should().Be(WorkloadCommandState.TimedOut);
        timedOut.Error.Should().Contain("Timed out");

        var alreadyDone = New();
        alreadyDone.CompleteWithResponse(success: true, responseJson: "ok", error: null, respondedAtUtc: Now.AddSeconds(1));
        alreadyDone.TimeOut(Now.AddSeconds(5));
        alreadyDone.State.Should().Be(WorkloadCommandState.Succeeded);
    }

    [Fact]
    public void Fail_completes_a_pending_row_with_a_default_message_when_blank()
    {
        var cmd = New();

        cmd.Fail("   ", Now.AddSeconds(1));

        cmd.State.Should().Be(WorkloadCommandState.Failed);
        cmd.Error.Should().Be("Command delivery failed.");
    }

    [Fact]
    public void CompleteWithResponse_failure_truncates_an_over_long_error_to_the_column_length()
    {
        var cmd = New();
        var longError = new string('x', 5000);

        cmd.CompleteWithResponse(success: false, responseJson: null, error: longError, respondedAtUtc: Now.AddSeconds(1));

        cmd.Error.Should().NotBeNull();
        cmd.Error!.Length.Should().Be(1024, "the error is truncated to the varchar(1024) column so the DB write never overflows");
    }

    [Fact]
    public void Fail_truncates_an_over_long_error_to_the_column_length()
    {
        var cmd = New();

        cmd.Fail(new string('y', 4096), Now.AddSeconds(1));

        cmd.Error!.Length.Should().Be(1024);
    }

    [Fact]
    public void Version_advances_on_each_state_transition()
    {
        var cmd = New();
        cmd.Version.Should().Be(0, "a freshly created row starts at version 0");

        cmd.MarkDelivered();
        cmd.Version.Should().Be(1, "delivery is a state change and must bump the concurrency token");

        cmd.CompleteWithResponse(success: true, responseJson: "{}", error: null, respondedAtUtc: Now.AddSeconds(1));
        cmd.Version.Should().Be(2, "completion is a state change and must bump the concurrency token");
    }

    [Fact]
    public void Version_does_not_advance_on_a_no_op_transition()
    {
        var cmd = New();
        cmd.CompleteWithResponse(success: true, responseJson: "ok", error: null, respondedAtUtc: Now.AddSeconds(1));
        var versionAfterComplete = cmd.Version;

        cmd.TimeOut(Now.AddSeconds(5));

        cmd.Version.Should().Be(versionAfterComplete, "a no-op terminal write must not bump the token");
    }
}
