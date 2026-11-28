using System.Text.Json.Serialization;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Blueprints;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(DeviceSelector), "device")]
[JsonDerivedType(typeof(CapabilitySelector), "capability")]
[JsonDerivedType(typeof(RoomSelector), "room")]
[JsonDerivedType(typeof(NumberSelector), "number")]
[JsonDerivedType(typeof(TimeRangeSelector), "time_range")]
[JsonDerivedType(typeof(BooleanSelector), "boolean")]
public abstract class SelectorBase
{
    [JsonPropertyName("type")]
    public abstract string Type { get; }
}

public sealed class DeviceSelector : SelectorBase
{
    public override string Type => "device";

    [JsonPropertyName("capability")]
    public string? Capability { get; init; }

    [JsonPropertyName("deviceType")]
    public string? DeviceType { get; init; }
}

public sealed class CapabilitySelector : SelectorBase
{
    public override string Type => "capability";

    [JsonPropertyName("deviceInputName")]
    public string DeviceInputName { get; init; } = null!;

    [JsonPropertyName("capabilityKinds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CapabilityKind>? RequiredCapabilityKinds { get; set; }
}

public sealed class RoomSelector : SelectorBase
{
    public override string Type => "room";
}

public sealed class NumberSelector : SelectorBase
{
    public override string Type => "number";

    [JsonPropertyName("min")]
    public double? Min { get; init; }

    [JsonPropertyName("max")]
    public double? Max { get; init; }

    [JsonPropertyName("step")]
    public double? Step { get; init; }

    [JsonPropertyName("unit")]
    public string? Unit { get; init; }
}

public sealed class TimeRangeSelector : SelectorBase
{
    public override string Type => "time_range";
}

public sealed class BooleanSelector : SelectorBase
{
    public override string Type => "boolean";
}

public sealed class BlueprintInputDefinition
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = null!;

    [JsonPropertyName("label")]
    public string Label { get; init; } = null!;

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("required")]
    public bool Required { get; init; } = true;

    [JsonPropertyName("default")]
    public object? Default { get; init; }

    [JsonPropertyName("selector")]
    public SelectorBase Selector { get; init; } = null!;

    [JsonPropertyName("visibleIf")]
    public object? VisibleIf { get; init; }
}

public sealed class BlueprintInputsManifest
{
    [JsonPropertyName("inputs")]
    public IReadOnlyList<BlueprintInputDefinition> Inputs { get; init; } = [];
}

public sealed record TimeRangeValue(
    [property: JsonPropertyName("start")] string Start,
    [property: JsonPropertyName("end")] string End);
