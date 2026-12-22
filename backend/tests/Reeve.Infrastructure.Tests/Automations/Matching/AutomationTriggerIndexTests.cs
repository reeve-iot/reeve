using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Matching;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Matching;

public sealed class AutomationTriggerIndexTests
{
    private static readonly Guid Watched = Guid.NewGuid();
    private static readonly string MotionTrigger =
        $$"""{"deviceId":"{{Watched}}","canonicalCapabilityKey":"sensor.motionDetected","toValue":"true"}""";

    private readonly AutomationView _view = new();
    private readonly WarningLog<AutomationTriggerIndex> _log = new();
    private readonly AutomationTriggerIndexes _indexes;

    public AutomationTriggerIndexTests() => _indexes = new AutomationTriggerIndexes(_view, _log);

    [Fact]
    public void Nothing_is_indexed_before_the_automations_are_loaded()
    {
        _indexes.TryGetCurrent().Should().BeNull();
    }

    [Fact]
    public void Each_trigger_is_found_by_what_it_watches()
    {
        _view.State = AutomationView.StateOf(
            (BuiltInTriggerTypes.StateChange, MotionTrigger),
            (BuiltInTriggerTypes.StateChange, $$"""{"helperId":"{{Watched}}","toValue":"true"}"""),
            (BuiltInTriggerTypes.DeviceEvent, $$"""{"deviceId":"{{Watched}}"}"""),
            (BuiltInTriggerTypes.Cron, """{"expression":"0 7 * * *"}"""),
            (BuiltInTriggerTypes.StateChange, MotionTrigger.Replace(Watched.ToString(), Guid.NewGuid().ToString(), StringComparison.Ordinal)));

        var index = _indexes.TryGetCurrent()!;

        var rows = _view.State.EnabledTriggers;
        index.OnDeviceState(Watched).Select(trigger => trigger.Row).Should().Equal(rows[0]);
        index.OnHelperState(Watched).Select(trigger => trigger.Row).Should().Equal(rows[1]);
        index.OnDeviceEvent(Watched).Select(trigger => trigger.Row).Should().Equal(rows[2]);
        _log.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("DeviceEvent", typeof(DeviceEventMatcher))]
    [InlineData("deviceevent", typeof(DeviceEventMatcher))]
    [InlineData("CameraObjectDetected", typeof(CameraObjectMatcher))]
    [InlineData("CameraSoundDetected", typeof(CameraSoundMatcher))]
    [InlineData("CameraPlateRecognized", typeof(CameraPlateMatcher))]
    [InlineData("CameraMotion", typeof(CameraMotionMatcher))]
    public void Each_event_type_gets_its_own_rules(string triggerTypeId, Type matcher)
    {
        _view.State = AutomationView.StateOf((triggerTypeId, $$"""{"deviceId":"{{Watched}}"}"""));

        _indexes.TryGetCurrent()!.OnDeviceEvent(Watched).Should().ContainSingle().Which.Matcher.Should().BeOfType(matcher);
    }

    [Fact]
    public void The_index_is_kept_while_the_automations_are_the_same_and_follows_them_when_they_change()
    {
        _view.State = AutomationView.StateOf((BuiltInTriggerTypes.StateChange, MotionTrigger));
        var first = _indexes.TryGetCurrent()!;
        _indexes.TryGetCurrent().Should().BeSameAs(first);

        _view.State = AutomationView.StateOf((BuiltInTriggerTypes.DeviceEvent, $$"""{"deviceId":"{{Watched}}"}"""));

        var second = _indexes.TryGetCurrent()!;
        second.OnDeviceState(Watched).Should().BeEmpty();
        second.OnDeviceEvent(Watched).Should().ContainSingle();
    }

    [Theory]
    [InlineData("StateChange", "not json")]
    [InlineData("StateChange", "[]")]
    [InlineData("StateChange", "{}")]
    [InlineData("StateChange", """{"deviceId":"11111111-1111-1111-1111-111111111111","capabilityKey":"state","toValue":"ON"}""")]
    [InlineData("StateChange", """{"helperId":"11111111-1111-1111-1111-111111111111","operator":"greater","toValue":"1"}""")]
    [InlineData("DeviceEvent", """{"deviceId":"lamp"}""")]
    [InlineData("CameraMotion", """{"edge":"\ud800"}""")]
    public void A_trigger_that_cannot_be_read_is_left_out_with_one_warning_and_the_others_stay(string triggerTypeId, string configurationJson)
    {
        _view.State = AutomationView.StateOf((triggerTypeId, configurationJson), (BuiltInTriggerTypes.StateChange, MotionTrigger));

        _indexes.TryGetCurrent()!.OnDeviceState(Watched).Should().ContainSingle();
        _indexes.TryGetCurrent();

        _log.Warnings.Should().ContainSingle().Which.Should().Contain(_view.State.EnabledTriggers[0].Id.ToString());
    }

    [Fact]
    public void A_filter_that_is_not_applied_is_named_and_the_trigger_stays()
    {
        _view.State = AutomationView.StateOf(
            (BuiltInTriggerTypes.CameraObjectDetected, $$"""{"deviceId":"{{Watched}}","minConfidence":75}"""));

        _indexes.TryGetCurrent()!.OnDeviceEvent(Watched).Should().ContainSingle();
        _log.Warnings.Should().ContainSingle().Which
            .Should().Contain("'75'").And.Contain(_view.State.EnabledTriggers[0].Id.ToString());
    }
}
