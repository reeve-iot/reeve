using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public static class UtilityType
{
    public const string Electricity = "Electricity";
    public const string Gas = "Gas";
    public const string Water = "Water";
    public const string Sewage = "Sewage";
    public const string Heat = "Heat";
}

public static class MeasurementKind
{
    public const string CumulativeCounter = "CumulativeCounter";
    public const string DeltaUsage = "DeltaUsage";
    public const string InstantaneousPower = "InstantaneousPower";
}

public static class TariffMode
{
    public const string SimpleComponents = "SimpleComponents";
    public const string AdvancedFormula = "AdvancedFormula";
}

public static class VariableKind
{
    public const string MeasuredUsage = "MeasuredUsage";
    public const string Constant = "Constant";
    public const string ScheduledCoefficient = "ScheduledCoefficient";
    public const string BillingPeriodValue = "BillingPeriodValue";
}

public static class ComponentType
{
    public const string PerUsage = "PerUsage";
    public const string PerScheduledUsage = "PerScheduledUsage";
    public const string FixedPerDay = "FixedPerDay";
    public const string FixedPerMonth = "FixedPerMonth";
    public const string FixedPerBillingPeriod = "FixedPerBillingPeriod";
}

public static class UtilityGranularity
{
    public const string Hour = "Hour";
    public const string Day = "Day";
    public const string Week = "Week";
    public const string Month = "Month";
    public const string BillingPeriod = "BillingPeriod";
}

public static class UtilityGroupBy
{
    public const string UtilityType = "UtilityType";
    public const string Room = "Room";
    public const string Device = "Device";
    public const string Meter = "Meter";
}

public static class UtilityScopeKind
{
    public const string WholeHome = "WholeHome";
    public const string Room = "Room";
    public const string SelectedDevices = "SelectedDevices";
    public const string SelectedMeter = "SelectedMeter";
    public const string MixedPartial = "MixedPartial";
}

#region Meters

public sealed record UtilityMeterResponse(
    Guid Id,
    string Name,
    string UtilityType,
    Guid SourceDeviceId,
    string SourceProperty,
    string Unit,
    string MeasurementKind,
    Guid? LocationId,
    string? LocationName,
    Guid? ParentMeterId,
    bool IncludeInCalculations,
    string? Description,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    bool SourceDeviceAvailable,
    bool MeasuresWholeSupply);

public sealed record CreateUtilityMeterRequest(
    [Required] [StringLength(200)] string Name,
    [Required] [StringLength(50)] string UtilityType,
    Guid SourceDeviceId,
    [Required] [StringLength(100)] string SourceProperty,
    [Required] [StringLength(32)] string Unit,
    [Required] [StringLength(50)] string MeasurementKind,
    Guid? LocationId,
    Guid? ParentMeterId,
    bool IncludeInCalculations,
    [StringLength(1000)] string? Description,
    bool? MeasuresWholeSupply = null);

public sealed record UpdateUtilityMeterRequest(
    [Required] [StringLength(200)] string Name,
    [Required] [StringLength(50)] string UtilityType,
    Guid SourceDeviceId,
    [Required] [StringLength(100)] string SourceProperty,
    [Required] [StringLength(32)] string Unit,
    [Required] [StringLength(50)] string MeasurementKind,
    Guid? LocationId,
    Guid? ParentMeterId,
    bool IncludeInCalculations,
    [StringLength(1000)] string? Description,
    bool? MeasuresWholeSupply = null);

/// <param name="Mains">The meters marked as measuring the whole supply on devices the caller can see.</param>
public sealed record MainMeterDevicesResponse(IReadOnlyCollection<MainMeterDevice> Mains)
{
    /// <summary>What to add up for the power the home draws now.</summary>
    public HomeElectricityCount? Draw { get; init; }

    /// <summary>What to add up for the energy the home has used.</summary>
    public HomeElectricityCount? Use { get; init; }
}

public static class HomeElectricityBasis
{
    public const string MainMeters = "MainMeters";
    public const string SubMeters = "SubMeters";
    public const string AllDevices = "AllDevices";
}

/// <param name="Basis">Whether every meter measuring the whole supply gives a reading (the result is exact), some do
/// not (incomplete), or every device that measures electricity is added up (approximate).</param>
/// <param name="Readings">The readings to add up. A client skips one that is unavailable or absent, and for the draw
/// a device whose readings add up to less than zero.</param>
/// <param name="SilentMains">The devices of the meters measuring the whole supply that gave no reading.</param>
/// <param name="LoneMeters">When the caller sees no meter measuring the whole supply, the counted devices that a meter
/// with no parent reads.</param>
public sealed record HomeElectricityCount(
    string Basis,
    IReadOnlyCollection<CountedReading> Readings,
    IReadOnlyCollection<NamedDevice> SilentMains,
    IReadOnlyCollection<NamedDevice> LoneMeters);

public sealed record CountedReading(Guid DeviceId, string DeviceName, string Property);

public sealed record NamedDevice(Guid DeviceId, string DeviceName);

/// <param name="KilowattHours">The home's use in the requested range, null when nothing was measured.</param>
/// <param name="Basis">One of <see cref="HomeElectricityBasis"/>.</param>
/// <param name="Counted">The devices whose use is added up.</param>
/// <param name="SilentMains">The devices of the meters measuring the whole supply that gave no reading.</param>
/// <param name="LoneMeters">When the caller sees no meter measuring the whole supply, the counted devices that a meter
/// with no parent reads.</param>
public sealed record HomeUseResponse(
    double? KilowattHours,
    string Basis,
    IReadOnlyCollection<NamedDevice> Counted,
    IReadOnlyCollection<NamedDevice> SilentMains,
    IReadOnlyCollection<NamedDevice> LoneMeters);

/// <param name="DeviceId">The device the main meter reads.</param>
/// <param name="SourceProperty">The property the main meter reads on that device.</param>
/// <param name="SubMeterDeviceIds">The devices of the electricity meters directly behind it that the caller can see.</param>
public sealed record MainMeterDevice(Guid DeviceId, string SourceProperty, IReadOnlyCollection<Guid> SubMeterDeviceIds);

/// <param name="MatchingUtilityTypes">Utility types derived from the unit; the dialog hard-filters its picker on
/// this, so an empty list means the property is offered nowhere.</param>
public sealed record AvailableMeterPropertyResponse(
    Guid DeviceId,
    string DeviceFriendlyName,
    string PropertyName,
    string? DisplayName,
    string? Unit,
    Guid? RoomId,
    string? RoomName,
    IReadOnlyList<string> MatchingUtilityTypes,
    string? SuggestedMeasurementKind);

#endregion

#region Tariff Plans

public sealed record TariffPlanResponse(
    Guid Id,
    string Name,
    string UtilityType,
    string Currency,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidTo,
    int BillingPeriodStartDay,
    string Mode,
    IReadOnlyCollection<TariffVariableResponse> Variables,
    TariffFormulaResponse? Formula,
    IReadOnlyCollection<TariffComponentResponse> Components,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record TariffPlanSummaryResponse(
    Guid Id,
    string Name,
    string UtilityType,
    string Currency,
    string Mode,
    DateTimeOffset UpdatedAtUtc);

public sealed record CreateTariffPlanRequest(
    [Required] [StringLength(200)] string Name,
    [Required] [StringLength(50)] string UtilityType,
    [Required] [StringLength(16)] string Currency,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidTo,
    int BillingPeriodStartDay,
    [Required] [StringLength(50)] string Mode);

public sealed record UpdateTariffPlanRequest(
    [Required] [StringLength(200)] string Name,
    [Required] [StringLength(50)] string UtilityType,
    [Required] [StringLength(16)] string Currency,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidTo,
    int BillingPeriodStartDay,
    [Required] [StringLength(50)] string Mode);

#endregion

#region Variables

public sealed record TariffVariableResponse(
    Guid Id,
    Guid TariffPlanId,
    string Name,
    string Kind,
    string? Unit,
    double? ConstantValue,
    string? MappingConfigJson,
    IReadOnlyCollection<ScheduledCoefficientRuleResponse> Rules);

public sealed record UpsertTariffVariableRequest(
    [StringLength(200)] [NoControlCharacters] string Name,
    [StringLength(256)] [NoControlCharacters] string Kind,
    [StringLength(256)] [NoControlCharacters] string? Unit,
    double? ConstantValue,
    [UnboundedText("free-form JSON payload")] string? MappingConfigJson);

#endregion

#region Formula

public sealed record TariffFormulaResponse(
    Guid Id,
    Guid TariffPlanId,
    string VariableCostExpression,
    string FixedCostExpression);

public sealed record UpsertTariffFormulaRequest(
    [StringLength(4096)] [NoControlCharacters(AllowLineBreaks = true)] string VariableCostExpression,
    [StringLength(4096)] [NoControlCharacters(AllowLineBreaks = true)] string FixedCostExpression);

public sealed record ValidateFormulaRequest(
    [StringLength(4096)] [NoControlCharacters(AllowLineBreaks = true)] string Expression);

public sealed record ValidateFormulaResponse(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyCollection<string> DetectedVariables);

public sealed record ParseFormulaVariablesResponse(
    IReadOnlyCollection<string> DetectedVariables);

#endregion

#region Components

public sealed record TariffComponentResponse(
    Guid Id,
    Guid TariffPlanId,
    string Name,
    string ComponentType,
    string? UsageVariableName,
    string? RateVariableName,
    double? FixedValue,
    string? Unit);

public sealed record UpsertTariffComponentRequest(
    [StringLength(200)] [NoControlCharacters] string Name,
    [StringLength(256)] [NoControlCharacters] string ComponentType,
    [StringLength(256)] [NoControlCharacters] string? UsageVariableName,
    [StringLength(256)] [NoControlCharacters] string? RateVariableName,
    double? FixedValue,
    [StringLength(256)] [NoControlCharacters] string? Unit);

#endregion

#region Scheduled Rules

public sealed record ScheduledCoefficientRuleResponse(
    Guid Id,
    Guid TariffVariableId,
    int Priority,
    byte DaysOfWeek,
    TimeOnly StartTime,
    TimeOnly EndTime,
    double Value,
    DateOnly? ValidFrom,
    DateOnly? ValidTo);

public sealed record UpsertScheduledCoefficientRuleRequest(
    int Priority,
    byte DaysOfWeek,
    TimeOnly StartTime,
    TimeOnly EndTime,
    double Value,
    DateOnly? ValidFrom,
    DateOnly? ValidTo);

#endregion

#region Preview

public sealed record ManualFormulaPreviewRequest(
    [StringLength(4096)] [NoControlCharacters(AllowLineBreaks = true)] string VariableCostExpression,
    [StringLength(4096)] [NoControlCharacters(AllowLineBreaks = true)] string FixedCostExpression,
    IReadOnlyDictionary<string, double> VariableValues,
    IReadOnlyDictionary<string, IReadOnlyCollection<ManualBucketValue>> ScheduledValues);

public sealed record ManualBucketValue(
    TimeOnly StartTime,
    TimeOnly EndTime,
    double Usage);

public sealed record ManualFormulaPreviewResponse(
    double VariableCost,
    double FixedCost,
    double TotalCost,
    string? ErrorMessage);

public sealed record HistoricalSensorPreviewRequest(
    Guid? MeterId,
    Guid? DeviceId,
    Guid? LocationId,
    bool WholeHome,
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    Guid TariffPlanId);

public sealed record HistoricalSensorPreviewResponse(
    double TotalUsage,
    string? Unit,
    double EstimatedCost,
    HistoricalPreviewDataQuality DataQuality)
{
    /// <summary>One of <see cref="HomeElectricityBasis"/> when the usage is the whole home's electricity, otherwise null.</summary>
    public string? Basis { get; init; }

    /// <summary>The devices of the meters measuring the whole supply that gave no reading.</summary>
    public IReadOnlyCollection<NamedDevice>? SilentMeters { get; init; }
}

public sealed record HistoricalPreviewDataQuality(
    IReadOnlyCollection<string> Warnings,
    double CoveragePercentage);

#endregion

#region Aggregation

public sealed record UtilityAggregationRequest(
    IReadOnlyCollection<string> UtilityTypes,
    IReadOnlyCollection<Guid>? MeterIds,
    IReadOnlyCollection<Guid>? DeviceIds,
    IReadOnlyCollection<Guid>? LocationIds,
    Guid? TariffPlanId,
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    [StringLength(256)] [NoControlCharacters] string Granularity,
    [StringLength(256)] [NoControlCharacters] string GroupBy,
    bool IncludeFixedCosts);

public sealed record UtilityAggregationResponse(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    IReadOnlyCollection<UtilityAggregationRow> Rows,
    UtilityScopeInfo Scope,
    IReadOnlyCollection<UtilityTimeSeriesPoint> TimeSeries,
    double EstimatedTotalCost);

public sealed record UtilityAggregationRow(
    string GroupKey,
    string DisplayName,
    string UtilityType,
    double Usage,
    string NormalizedUnit,
    double EstimatedVariableCost,
    double EstimatedFixedCost,
    double EstimatedTotalCost,
    double SharePercentage,
    IReadOnlyCollection<string> QualityWarnings,
    IReadOnlyCollection<UtilityAggregationRow>? Children = null);

public sealed record UtilityScopeInfo(
    string ScopeKind,
    double? MainMeterUsage,
    double? SumOfChildrenUsage,
    double? UnassignedUsage,
    double? CoveragePercentage)
{
    /// <summary>One of <see cref="HomeElectricityBasis"/> when the electricity figures are the whole home's,
    /// otherwise null.</summary>
    public string? Basis { get; init; }

    /// <summary>The devices of the meters measuring the whole supply that gave no reading.</summary>
    public IReadOnlyCollection<NamedDevice>? SilentMeters { get; init; }
}

public sealed record UtilityTimeSeriesPoint(
    DateTimeOffset Bucket,
    double Usage,
    double EstimatedCost);

#endregion
