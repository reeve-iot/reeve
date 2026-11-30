using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Automations;

namespace Reeve.Application.Tests.Automations;

public sealed class WorkflowInputSignatureChangeTests
{
    private static string Params(params object[] declared) => JsonSerializer.Serialize(declared);

    private static object Param(string name, string type = "String", bool required = false, string? displayName = null) =>
        new { name, displayName = displayName ?? name, type, isRequired = required };

    private static string Inputs(object values) => JsonSerializer.Serialize(values);

    [Fact]
    public void An_unchanged_signature_breaks_nothing_even_an_automation_that_never_fit_it()
    {
        var declared = Params(Param("Room", required: true));

        var change = WorkflowInputSignatureChange.Between(declared, declared);

        change.IsEmpty.Should().BeTrue();
        change.BreakageFor(null).Should().BeNull();
    }

    [Fact]
    public void Relabelling_or_reordering_parameters_is_not_a_signature_change()
    {
        var before = Params(Param("Room", displayName: "Room"), Param("Level", "Number", required: true));
        var after = Params(Param("Level", "number", required: true), Param("Room", displayName: "Which room"));

        var change = WorkflowInputSignatureChange.Between(before, after);

        change.IsEmpty.Should().BeTrue();
        change.BreakageFor(Inputs(new { })).Should().BeNull();
    }

    [Fact]
    public void A_new_required_parameter_the_automation_does_not_set_breaks_it()
    {
        var change = WorkflowInputSignatureChange.Between(
            Params(Param("Room")), Params(Param("Room"), Param("Target", "Number", required: true, displayName: "Target level")));

        change.BreakageFor(Inputs(new { Room = "kitchen" })).Should().Contain("'Target level' is now required");
    }

    [Fact]
    public void A_new_required_parameter_the_automation_already_sets_breaks_nothing()
    {
        var change = WorkflowInputSignatureChange.Between(
            Params(Param("Room")), Params(Param("Room"), Param("Target", "Number", required: true)));

        change.BreakageFor(Inputs(new { Room = "kitchen", Target = 0 })).Should().BeNull();
    }

    [Fact]
    public void A_new_required_boolean_is_never_missing_because_the_form_always_has_an_answer_for_it()
    {
        var change = WorkflowInputSignatureChange.Between(null, Params(Param("Loud", "Boolean", required: true)));

        change.BreakageFor(null).Should().BeNull();
    }

    [Fact]
    public void A_new_optional_parameter_breaks_nothing()
    {
        var change = WorkflowInputSignatureChange.Between(Params(Param("Room")), Params(Param("Room"), Param("Note")));

        change.IsEmpty.Should().BeFalse();
        change.BreakageFor(Inputs(new { Room = "kitchen" })).Should().BeNull();
    }

    [Fact]
    public void Making_a_parameter_required_breaks_only_the_automations_that_leave_it_blank()
    {
        var change = WorkflowInputSignatureChange.Between(Params(Param("Room")), Params(Param("Room", required: true)));

        change.BreakageFor(Inputs(new { Room = "  " })).Should().Contain("'Room' is now required");
        change.BreakageFor(Inputs(new { Room = "kitchen" })).Should().BeNull();
    }

    [Fact]
    public void Removing_a_parameter_breaks_the_automations_that_set_it_and_no_others()
    {
        var change = WorkflowInputSignatureChange.Between(Params(Param("Room"), Param("Level")), Params(Param("Room")));

        change.BreakageFor(Inputs(new { Room = "kitchen", Level = "high" })).Should().Contain("'Level' was removed or renamed");
        change.BreakageFor(Inputs(new { Room = "kitchen" })).Should().BeNull();
    }

    [Fact]
    public void A_rename_breaks_an_automation_that_set_the_old_name()
    {
        var change = WorkflowInputSignatureChange.Between(
            Params(Param("Room", required: true)), Params(Param("Area", required: true)));

        var reason = change.BreakageFor(Inputs(new { Room = "kitchen" }));

        reason.Should().Contain("'Room' was removed or renamed").And.Contain("'Area' is now required");
    }

    [Fact]
    public void Retyping_a_parameter_breaks_the_automations_that_set_it_and_no_others()
    {
        var change = WorkflowInputSignatureChange.Between(Params(Param("Target", "Device")), Params(Param("Target", "Scene")));

        change.BreakageFor(Inputs(new { Target = "dev-1" })).Should().Contain("changed type from Device to Scene");
        change.BreakageFor(Inputs(new { })).Should().BeNull();
    }

    [Fact]
    public void A_required_parameter_retyped_so_the_old_value_no_longer_fills_it_is_reported_as_the_retype()
    {
        var change = WorkflowInputSignatureChange.Between(
            Params(Param("Lamp", "Device", required: true)), Params(Param("Lamp", "Property<Boolean>", required: true)));

        var reason = change.BreakageFor(Inputs(new { Lamp = "dev-1" }));

        reason.Should().Contain("changed type from Device to Property<Boolean>").And.NotContain("now required");
    }

    [Fact]
    public void A_mismatch_on_a_parameter_the_publish_did_not_touch_is_not_blamed_on_it()
    {
        var change = WorkflowInputSignatureChange.Between(
            Params(Param("Room", required: true)), Params(Param("Room", required: true), Param("Note")));

        change.BreakageFor(Inputs(new { })).Should().BeNull();
    }

    private const string DeviceId = "11111111-1111-1111-1111-111111111111";

    [Theory]
    [InlineData("\"11111111-1111-1111-1111-111111111111:light.isOn\"")]
    [InlineData("{}")]
    [InlineData("{\"deviceId\":\"11111111-1111-1111-1111-111111111111\"}")]
    [InlineData("{\"deviceId\":\"11111111-1111-1111-1111-111111111111\",\"key\":\"light.isOn\",\"extra\":1}")]
    [InlineData("{\"deviceId\":\"not-a-guid\",\"key\":\"light.isOn\"}")]
    [InlineData("null")]
    public void A_property_binding_that_is_not_the_one_json_form_does_not_fill_a_required_one(string binding)
    {
        var change = WorkflowInputSignatureChange.Between(null, Params(Param("Lamp", "Property<Boolean>", required: true)));

        change.BreakageFor($"{{\"Lamp\":{binding}}}").Should().Contain("now required");
    }

    [Theory]
    [InlineData("light.isOn")]
    [InlineData("switch.channels[2].isOn")]
    [InlineData("light.color")]
    [InlineData("vendor.anything")]
    public void A_property_binding_in_its_one_json_form_fills_a_required_one_whatever_its_key_names(string key)
    {
        var change = WorkflowInputSignatureChange.Between(null, Params(Param("Lamp", "Property<Boolean>", required: true)));

        change.BreakageFor(Inputs(new { Lamp = new { deviceId = DeviceId, key } })).Should().BeNull();
        change.BreakageFor(Inputs(new { Lamp = new { deviceId = Guid.NewGuid().ToString("D"), key } })).Should().BeNull();
    }

    [Theory]
    [InlineData("[{\"name\":\"Room\",\"isRequired\":true}]")]
    [InlineData("[{\"name\":\"Room\",\"type\":\"\",\"isRequired\":true}]")]
    [InlineData("[{\"name\":\"Room\",\"type\":null,\"isRequired\":true}]")]
    [InlineData("[{\"name\":\"Room\",\"type\":\"   \",\"isRequired\":true}]")]
    public void A_parameter_list_with_an_untyped_entry_declares_nothing_rather_than_a_wildcard(string untyped)
    {
        var change = WorkflowInputSignatureChange.Between(untyped, Params(Param("Room", required: true)));

        change.BreakageFor(Inputs(new { Room = "porch" })).Should().BeNull();
        change.BreakageFor(Inputs(new { })).Should().Contain("'Room' is now required").And.NotContain("Any");
    }

    [Fact]
    public void Unreadable_automation_inputs_count_as_setting_nothing()
    {
        var change = WorkflowInputSignatureChange.Between(null, Params(Param("Room", required: true)));

        change.BreakageFor("{not json").Should().Contain("'Room' is now required");
    }

    [Fact]
    public void Inputs_that_never_changed_signature_are_not_disabled_when_every_required_parameter_is_filled()
    {
        var declared = Params(Param("Room", required: true), Param("Note"));

        WorkflowInputSignatureChange.WouldNotDisable(null, declared, Inputs(new { Room = "kitchen" })).Should().BeTrue();
    }

    [Fact]
    public void Inputs_with_a_required_parameter_left_empty_would_still_be_disabled()
    {
        var declared = Params(Param("Room", required: true));

        WorkflowInputSignatureChange.WouldNotDisable(null, declared, Inputs(new { Other = "x" })).Should().BeFalse();
        WorkflowInputSignatureChange.WouldNotDisable(null, declared, null).Should().BeFalse();
    }

    [Fact]
    public void Any_inputs_are_kept_by_a_version_that_declares_nothing()
    {
        WorkflowInputSignatureChange.WouldNotDisable(null, null, Inputs(new { Room = "kitchen" })).Should().BeTrue();
    }

    public static TheoryData<string, string, string, string> DisableReasons => new()
    {
        { "missing", Params(Param("Room")), Params(Param("Room"), Param("Target", "Number", required: true)), Inputs(new { Room = "kitchen" }) },
        { "retyped", Params(Param("Delay", "Number")), Params(Param("Delay", "String")), Inputs(new { Delay = 5 }) },
        { "removed", Params(Param("Room"), Param("Level")), Params(Param("Room")), Inputs(new { Room = "kitchen", Level = "high" }) },
        { "renamed", Params(Param("Room", required: true)), Params(Param("Area", required: true)), Inputs(new { Room = "kitchen" }) },
    };

    [Theory]
    [MemberData(nameof(DisableReasons))]
    public void The_cascade_and_the_repairable_check_agree_right_after_a_publish_that_breaks_the_automation(
        string cause, string before, string after, string inputs)
    {
        var cascadeDisables = WorkflowInputSignatureChange.Between(before, after).BreakageFor(inputs) is not null;

        cascadeDisables.Should().BeTrue(cause);
        WorkflowInputSignatureChange.WouldNotDisable(before, after, inputs).Should().Be(!cascadeDisables);
    }

    [Theory]
    [InlineData("missing", "{\"Room\":\"kitchen\",\"Target\":3}")]
    [InlineData("retyped", "{}")]
    [InlineData("removed", "{\"Room\":\"kitchen\"}")]
    [InlineData("renamed", "{\"Area\":\"kitchen\"}")]
    public void Each_disable_cause_clears_once_the_stored_inputs_no_longer_trip_it(string cause, string fixedInputs)
    {
        var (before, after, broken) = DisableReasons.Select(row => (row.Data.Item1, row.Data.Item2, row.Data.Item3, row.Data.Item4))
            .Where(row => row.Item1 == cause).Select(row => (row.Item2, row.Item3, row.Item4)).Single();

        WorkflowInputSignatureChange.WouldNotDisable(before, after, broken).Should().BeFalse();
        WorkflowInputSignatureChange.WouldNotDisable(before, after, fixedInputs).Should().BeTrue();
    }

    [Fact]
    public void An_automation_whose_inputs_were_rewritten_against_the_current_signature_is_checked_only_for_required_values()
    {
        var current = Params(Param("Delay", "String"), Param("Room", required: true));

        WorkflowInputSignatureChange.WouldNotDisable(null, current, Inputs(new { Delay = "5", Room = "kitchen" })).Should().BeTrue();
        WorkflowInputSignatureChange.WouldNotDisable(null, current, Inputs(new { Delay = "5" })).Should().BeFalse();
    }

    [Fact]
    public void Publishing_the_signature_back_clears_the_cause()
    {
        var before = Params(Param("Delay", "Number"));

        WorkflowInputSignatureChange.WouldNotDisable(before, Params(Param("Delay", "String")), Inputs(new { Delay = 5 })).Should().BeFalse();
        WorkflowInputSignatureChange.WouldNotDisable(before, before, Inputs(new { Delay = 5 })).Should().BeTrue();
    }

    [Fact]
    public void A_required_channel_parameter_is_filled_only_by_a_complete_property_object()
    {
        var change = WorkflowInputSignatureChange.Between(null, Params(Param("Plug", "OutletChannel", required: true)));
        var target = new { deviceId = Guid.NewGuid().ToString("D"), key = "outlet.channels[1].isOn" };

        change.BreakageFor(Inputs(new { Plug = target })).Should().BeNull();
        change.BreakageFor(Inputs(new { Plug = $"{target.deviceId}:{target.key}" })).Should().NotBeNull();
        change.BreakageFor(Inputs(new { })).Should().NotBeNull();
    }
}
