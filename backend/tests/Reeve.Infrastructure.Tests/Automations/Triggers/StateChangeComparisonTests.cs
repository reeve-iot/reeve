using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class StateChangeComparisonTests
{
    [Theory]
    [InlineData(null, StateChangeComparison.Equal)]
    [InlineData("", StateChangeComparison.Equal)]
    [InlineData("   ", StateChangeComparison.Equal)]
    [InlineData("eq", StateChangeComparison.Equal)]
    [InlineData("GT", StateChangeComparison.GreaterThan)]
    [InlineData(" lte ", StateChangeComparison.LessThanOrEqual)]
    public void Resolves_a_stored_operator(string? raw, string expected)
    {
        StateChangeComparison.TryResolveOperator(raw, out var resolved).Should().BeTrue();
        resolved.Should().Be(expected);
    }

    [Theory]
    [InlineData("greater")]
    [InlineData(">")]
    [InlineData("equals")]
    public void Refuses_an_unrecognised_operator_rather_than_degrading_to_equality(string raw)
    {
        StateChangeComparison.TryResolveOperator(raw, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(StateChangeComparison.Equal, "true", "true", true)]
    [InlineData(StateChangeComparison.Equal, "false", "true", false)]
    [InlineData(StateChangeComparison.Equal, "heat", "heat", true)]
    [InlineData(StateChangeComparison.NotEqual, "false", "true", true)]
    [InlineData(StateChangeComparison.NotEqual, "true", "true", false)]
    [InlineData(StateChangeComparison.GreaterThan, "22.5", "22", true)]
    [InlineData(StateChangeComparison.GreaterThan, "22", "22", false)]
    [InlineData(StateChangeComparison.GreaterThanOrEqual, "22", "22", true)]
    [InlineData(StateChangeComparison.LessThan, "19.9", "20", true)]
    [InlineData(StateChangeComparison.LessThan, "20", "20", false)]
    [InlineData(StateChangeComparison.LessThanOrEqual, "20", "20", true)]
    [InlineData(StateChangeComparison.LessThan, "-3", "0", true)]
    [InlineData(StateChangeComparison.GreaterThan, "warm", "22", false)]
    [InlineData(StateChangeComparison.LessThan, "19.9", "cold", false)]
    [InlineData(StateChangeComparison.LessThan, "19,9", "20", false)]
    public void Evaluates_the_operator(string @operator, string value, string target, bool expected) =>
        Satisfies(@operator, value, target, StateChangeValueForm.Text).Should().Be(expected);

    [Theory]
    [InlineData("1E+16", "10000000000000000", StateChangeValueForm.Number, true)]
    [InlineData("1E-05", "0.00001", StateChangeValueForm.Number, true)]
    [InlineData("21.5", "21.50", StateChangeValueForm.Number, true)]
    [InlineData("21.5", "21.6", StateChangeValueForm.Number, false)]
    [InlineData("1E+16", "10000000000000000", StateChangeValueForm.HelperJson, true)]
    [InlineData("21.5", "21.50", StateChangeValueForm.HelperJson, true)]
    [InlineData("\"zażółć\"", "\"za\\u017C\\u00F3\\u0142\\u0107\"", StateChangeValueForm.HelperJson, true)]
    [InlineData("\"R&B\"", "\"R\\u0026B\"", StateChangeValueForm.HelperJson, true)]
    [InlineData("\"home\"", "\"away\"", StateChangeValueForm.HelperJson, false)]
    [InlineData("\"home\"", "home", StateChangeValueForm.HelperJson, false)]
    [InlineData("\"1.1\"", "\"1.10\"", StateChangeValueForm.HelperJson, false)]
    [InlineData("locked", "unlocked", StateChangeValueForm.Text, false)]
    public void Equality_compares_what_the_values_mean_rather_than_how_they_were_written(
        string value, string target, StateChangeValueForm form, bool same)
    {
        Satisfies(StateChangeComparison.Equal, value, target, form).Should().Be(same);
        Satisfies(StateChangeComparison.NotEqual, value, target, form).Should().Be(!same);
    }

    [Fact]
    public void A_helper_text_value_equals_the_text_written_by_the_automation_form()
    {
        var stored = HelperJsonText.Write("Zażółć gęślą jaźń & co");
        Satisfies(StateChangeComparison.Equal, stored, "\"Zażółć gęślą jaźń & co\"", StateChangeValueForm.HelperJson)
            .Should().BeTrue();
    }

    [Fact]
    public void A_helper_value_holding_a_lone_surrogate_is_unequal_rather_than_a_failure()
    {
        var broken = "\"" + '\uD800' + "\"";

        Satisfies(StateChangeComparison.Equal, broken, "\"x\"", StateChangeValueForm.HelperJson).Should().BeFalse();
        Satisfies(StateChangeComparison.NotEqual, broken, "\"x\"", StateChangeValueForm.HelperJson).Should().BeTrue();
        Satisfies(StateChangeComparison.Equal, "\"x\"", broken, StateChangeValueForm.HelperJson).Should().BeFalse();
    }

    [Theory]
    [InlineData("lock.changedBy", StateChangeValueForm.Text)]
    [InlineData("coordinator.firmwareVersion", StateChangeValueForm.Text)]
    [InlineData("light.effect", StateChangeValueForm.Text)]
    [InlineData("switch.channels[0].isOn", StateChangeValueForm.Text)]
    [InlineData("sensor.temperature", StateChangeValueForm.Number)]
    [InlineData("no.such.capability", StateChangeValueForm.Text)]
    [InlineData(null, StateChangeValueForm.Text)]
    public void Compares_numerically_only_for_a_number_capability(string? canonicalCapabilityKey, StateChangeValueForm expected) =>
        StateChangeValue.FormOfCapability(canonicalCapabilityKey).Should().Be(expected);

    [Theory]
    [InlineData(StateChangeComparison.Equal)]
    [InlineData(StateChangeComparison.NotEqual)]
    [InlineData(StateChangeComparison.GreaterThan)]
    [InlineData(StateChangeComparison.LessThan)]
    public void An_absent_observed_value_satisfies_nothing(string @operator)
    {
        Satisfies(@operator, null, "22", StateChangeValueForm.Number).Should().BeFalse();
        Satisfies(@operator, string.Empty, "22", StateChangeValueForm.Number).Should().BeFalse();
    }

    [Theory]
    [InlineData("true", "true", true)]
    [InlineData("false", "true", false)]
    [InlineData("heat", "cool", false)]
    [InlineData("19.9", "20", false)]
    [InlineData(null, "20", false)]
    [InlineData("1.1", "1.10", false)]
    [InlineData("007", "7", false)]
    [InlineData(" 5", "5", false)]
    [InlineData("12345678901234567", "12345678901234568", false)]
    [InlineData("\"a\"", "\"\\u0061\"", false)]
    public void A_text_value_equals_only_the_identical_text(string? current, string target, bool same)
    {
        Satisfies(StateChangeComparison.Equal, current, target, StateChangeValueForm.Text).Should().Be(same);
        StateChangeComparison.SameValue(current, StateChangeValue.Of(target, StateChangeValueForm.Text)).Should().Be(same);
    }

    [Theory]
    [InlineData(StateChangeComparison.GreaterThan, true)]
    [InlineData(StateChangeComparison.LessThanOrEqual, true)]
    [InlineData(StateChangeComparison.Equal, false)]
    [InlineData(StateChangeComparison.NotEqual, false)]
    public void Classifies_which_operators_compare_numerically(string @operator, bool expected) =>
        StateChangeComparison.IsNumeric(@operator).Should().Be(expected);

    [Theory]
    [InlineData(null, null)]
    [InlineData("eq", null)]
    [InlineData("lt", null)]
    [InlineData("eq", "20")]
    [InlineData(null, "20")]
    public void Accepts_a_configuration_the_runtime_can_honour(string? @operator, string? fromValue) =>
        StateChangeComparison.DescribeConfigurationRefusal(@operator, fromValue).Should().BeNull();

    [Fact]
    public void Refuses_an_unrecognised_operator_at_admission() =>
        StateChangeComparison.DescribeConfigurationRefusal("greater", null)
            .Should().NotBeNull().And.Subject.ToString().Should().Contain("greater").And.Contain("gte");

    [Theory]
    [InlineData("""{"deviceId":"0b8f6a8e-6d3e-4f0b-9a52-1f1a3c1e2d4b","fromValue":null,"toValue":"500","operator":"gt","canonicalCapabilityKey":"sensor.power"}""")]
    [InlineData("""{"deviceId":"0b8f6a8e-6d3e-4f0b-9a52-1f1a3c1e2d4b","toValue":"500","operator":"gt","canonicalCapabilityKey":"sensor.power"}""")]
    public void Accepts_the_comparison_trigger_the_editor_sends(string payload) =>
        StateChangeComparison.DescribeConfigurationRefusal(TriggerConfigJson.Parse(payload)).Should().BeNull();

    [Fact]
    public void Refuses_a_comparison_payload_that_names_a_from_value() =>
        StateChangeComparison.DescribeConfigurationRefusal(TriggerConfigJson.Parse(
                """{"deviceId":"0b8f6a8e-6d3e-4f0b-9a52-1f1a3c1e2d4b","fromValue":"400","toValue":"500","operator":"gt","canonicalCapabilityKey":"sensor.power"}"""))
            .Should().NotBeNull();

    [Fact]
    public void Refuses_an_operator_combined_with_a_from_value() =>
        StateChangeComparison.DescribeConfigurationRefusal("lt", "20")
            .Should().NotBeNull().And.Subject.ToString().Should().Contain("fromValue");

    private static bool Satisfies(string @operator, string? value, string target, StateChangeValueForm form) =>
        StateChangeComparison.Satisfies(@operator, value, StateChangeValue.Of(target, form));
}
