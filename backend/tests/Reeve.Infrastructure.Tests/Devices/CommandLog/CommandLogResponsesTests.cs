using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Devices.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.CommandLog;

public sealed class CommandLogResponsesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private static DeviceCommandLog Stored(Guid id, int minute, CommandExecutionStatus status = CommandExecutionStatus.Accepted) =>
        new(id, Guid.NewGuid(), null, "stored", null, status, Now.AddMinutes(minute));

    private static FinishedDeviceCommand Finished(Guid id, int minute) =>
        new(id, null, null, "finished", null, CommandExecutionStatus.Accepted, null, Now.AddMinutes(minute), Now.AddMinutes(minute));

    [Fact]
    public void A_stored_command_still_pending_is_shown_as_interrupted()
    {
        var shown = CommandLogResponses.Of([Stored(Guid.NewGuid(), 0, CommandExecutionStatus.Pending)], [], SenderNames.Nobody);

        var response = shown.Should().ContainSingle().Subject;
        response.Status.Should().Be(nameof(CommandExecutionStatus.TimedOut));
        response.FailureReason.Should().Be(DeviceCommandLog.InterruptedReason);
    }

    [Fact]
    public void Stored_and_just_finished_commands_are_shown_once_each_newest_first_and_twenty_at_most()
    {
        var both = Guid.NewGuid();
        var stored = Enumerable.Range(0, 19).Select(minute => Stored(Guid.NewGuid(), minute)).Append(Stored(both, 30)).ToArray();
        var newest = Guid.NewGuid();

        var shown = CommandLogResponses.Of(stored, [Finished(both, 30), Finished(newest, 40)], SenderNames.Nobody);

        shown.Should().HaveCount(20);
        shown.Select(command => command.Id).Should().StartWith([newest, both]).And.OnlyHaveUniqueItems();
        shown.Select(command => command.CreatedAtUtc).Should().BeInDescendingOrder();
    }
}
