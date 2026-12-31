using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class AutomationDisableReasonTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);

    private static AutomationHold Held(string? detail) => new(Guid.NewGuid(), AutomationDisabledReasons.DeviceModel, detail, Now);

    [Fact]
    public void A_cause_longer_than_the_column_is_cut_instead_of_making_the_hold_unsavable()
    {
        Held(new string('x', 5000)).Detail!.Length.Should().BeLessThanOrEqualTo(1024);
    }

    [Fact]
    public void A_cause_cut_at_the_column_never_leaves_half_a_surrogate_pair()
    {
        var stored = Held(new string('x', 1022) + "\U0001F4A1" + new string('y', 50)).Detail!;

        stored.Length.Should().BeLessThanOrEqualTo(1024);
        char.IsHighSurrogate(stored[^2]).Should().BeFalse();
        stored.Should().EndWith("…");
    }

    [Theory]
    [InlineData(AutomationDisabledReasons.DeviceModel, "Channel 3 of device 'Hallway' is no longer declared.", "Channel 3 of device 'Hallway' is no longer declared")]
    [InlineData(AutomationDisabledReasons.DeviceModel, null, "a device it uses changed")]
    [InlineData(AutomationDisabledReasons.DeviceModel, "  ", "a device it uses changed")]
    [InlineData(AutomationDisabledReasons.WorkflowInputsChanged, "'Room' was removed.", "'Room' was removed")]
    [InlineData(AutomationDisabledReasons.WorkflowInputsChanged, null, "its workflow's inputs changed")]
    public void The_alert_sentence_names_the_recorded_cause_and_falls_back_to_the_generic_sentence_without_one(string reason, string? detail, string sentence)
    {
        AutomationDisabledReasons.Explain(reason, detail).Should().Be(sentence);
    }
}
