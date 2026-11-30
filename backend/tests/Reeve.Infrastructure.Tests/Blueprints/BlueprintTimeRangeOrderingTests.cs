using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Blueprints;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintTimeRangeOrderingTests
{
    [Fact]
    public void InvalidStartFormat_ShortHour_FiresBeforeOrderingCheck_ReturnsInvalidStart()
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(
            input,
            new TimeRangeValue("9:00", "12:00"));

        error.Should().Be("time_range.invalid_start",
            @"format validation must fire before the ordering check; '9:00' fails ^\d{2}:\d{2}$");
    }

    [Fact]
    public void InvalidStartFormat_AlphaValue_ReturnsInvalidStart()
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(
            input,
            new TimeRangeValue("noon", "12:00"));

        error.Should().Be("time_range.invalid_start",
            "non-digit start string must return time_range.invalid_start");
    }

    [Fact]
    public void InvalidEndFormat_FiresBeforeOrderingCheck_ReturnsInvalidEnd()
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(
            input,
            new TimeRangeValue("08:00", "notavalid"));

        error.Should().Be("time_range.invalid_end",
            "a non-matching end string must produce time_range.invalid_end, not start_after_end");
    }

    [Fact]
    public void BothInvalidFormat_StartSideErrors_First()
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(
            input,
            new TimeRangeValue("bad", "alsobad"));

        error.Should().Be("time_range.invalid_start",
            "start format is checked before end format; only the first error is returned");
    }

    [Fact]
    public void OutOfRangeHour_PassesRegex_TreatedAsRawMinutes_ReturnsStartAfterEnd()
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(
            input,
            new TimeRangeValue("25:00", "12:00"));

        error.Should().Be("time_range.start_after_end",
            "KNOWN LIMITATION: '25:00' passes the HH:mm regex and is treated as 1500 min; " +
            "if stricter range validation (hours 0-23, minutes 0-59) is added later " +
            "this assertion will need to change to time_range.invalid_start");
    }

    [Fact]
    public void NullValue_RequiredInput_ReturnsInputRequired_NotStartAfterEnd()
    {
        var input = InputDef("tr", new TimeRangeSelector(), required: true);

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, null);

        error.Should().Be("input.required",
            "null value on a required input must return the established error code, not the code");
    }

    [Fact]
    public void NullValue_OptionalWithDefault_ReturnsNull()
    {
        var input = new BlueprintInputDefinition
        {
            Name = "tr",
            Label = "tr",
            Required = false,
            Default = new TimeRangeValue("08:00", "20:00"),
            Selector = new TimeRangeSelector(),
        };

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, null);

        error.Should().BeNull(
            "optional input with a default and null value should not produce any error");
    }

    [Fact]
    public void NullStartProperty_WithValidEnd_ReturnsInvalidStart()
    {
        var input = InputDef("tr", new TimeRangeSelector());
        using var doc = JsonDocument.Parse("""{"start":null,"end":"20:00"}""");

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, doc.RootElement);

        error.Should().Be("time_range.invalid_start",
            "null start property must trigger time_range.invalid_start regardless of end value");
    }

    [Fact]
    public void NullEndProperty_WithValidStart_ReturnsInvalidEnd()
    {
        var input = InputDef("tr", new TimeRangeSelector());
        using var doc = JsonDocument.Parse("""{"start":"08:00","end":null}""");

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, doc.RootElement);

        error.Should().Be("time_range.invalid_end",
            "null end property must trigger time_range.invalid_end regardless of start value");
    }

    [Fact]
    public void OneMinuteInversion_ReturnsStartAfterEnd()
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(
            input,
            new TimeRangeValue("00:01", "00:00"));

        error.Should().Be("time_range.start_after_end",
            "even a one-minute inversion (00:01 > 00:00) must be rejected");
    }

    private static BlueprintInputDefinition InputDef(string name, SelectorBase selector, bool required = true) =>
        new()
        {
            Name = name,
            Label = name,
            Required = required,
            Selector = selector,
        };
}
