namespace Reeve.Domain.Entities;

public enum UtilityType
{
    Electricity = 0,
    Gas = 1,
    Water = 2,
    Sewage = 3,
    Heat = 4
}

public enum MeasurementKind
{
    CumulativeCounter = 0,
    DeltaUsage = 1,
    InstantaneousPower = 2
}

public enum TariffMode
{
    SimpleComponents = 0,
    AdvancedFormula = 1
}

public enum TariffVariableKind
{
    MeasuredUsage = 0,
    Constant = 2,
    ScheduledCoefficient = 3,
    BillingPeriodValue = 4
}

public enum TariffComponentType
{
    PerUsage = 0,
    PerScheduledUsage = 1,
    FixedPerDay = 2,
    FixedPerMonth = 3,
    FixedPerBillingPeriod = 4
}

public sealed class UtilityMeter
{
    private UtilityMeter()
    {
    }

    public UtilityMeter(Guid id,
                        string name,
                        UtilityType utilityType,
                        Guid sourceDeviceId,
                        string sourceProperty,
                        string unit,
                        MeasurementKind measurementKind,
                        Guid? locationId,
                        Guid? parentMeterId,
                        bool includeInCalculations,
                        string? description,
                        DateTimeOffset createdAtUtc,
                        bool measuresWholeSupply = false)
    {
        EnsureMaySupply(measuresWholeSupply, utilityType, parentMeterId, includeInCalculations);
        MeasuresWholeSupply = measuresWholeSupply;
        Id = id == Guid.Empty ? throw new ArgumentException("Utility meter id is required.", nameof(id)) : id;
        Name = NormalizeRequired(name, nameof(name));
        UtilityType = utilityType;
        SourceDeviceId = sourceDeviceId == Guid.Empty ? throw new ArgumentException("Source device id is required.", nameof(sourceDeviceId)) : sourceDeviceId;
        SourceProperty = NormalizeRequired(sourceProperty, nameof(sourceProperty));
        Unit = NormalizeRequired(unit, nameof(unit));
        MeasurementKind = measurementKind;
        LocationId = locationId;
        ParentMeterId = parentMeterId;
        IncludeInCalculations = includeInCalculations;
        Description = NormalizeOptional(description);
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public static UtilityMeter ForDeviceCounter(Guid deviceId, string deviceName, string property, Room? room) =>
        new(Guid.NewGuid(), deviceName, UtilityType.Electricity, deviceId, property, "watt_hour",
            MeasurementKind.CumulativeCounter, room?.Id, null, true, null, DateTimeOffset.UnixEpoch)
        {
            Location = room,
        };

    public Guid Id { get; private set; }
    public string Name { get; private set; } = null!;
    public UtilityType UtilityType { get; private set; }
    public Guid SourceDeviceId { get; private set; }
    public string SourceProperty { get; private set; } = null!;
    public string Unit { get; private set; } = null!;
    public MeasurementKind MeasurementKind { get; private set; }
    public Guid? LocationId { get; private set; }
    public Room? Location { get; private set; }
    public Guid? ParentMeterId { get; private set; }
    public UtilityMeter? ParentMeter { get; private set; }
    public bool IncludeInCalculations { get; private set; }
    public bool MeasuresWholeSupply { get; private set; }
    public string? Description { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void ReadFrom(Guid sourceDeviceId, DateTimeOffset updatedAtUtc)
    {
        SourceDeviceId = sourceDeviceId == Guid.Empty ? throw new ArgumentException("Source device id is required.", nameof(sourceDeviceId)) : sourceDeviceId;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void Update(string name,
                       UtilityType utilityType,
                       Guid sourceDeviceId,
                       string sourceProperty,
                       string unit,
                       MeasurementKind measurementKind,
                       Guid? locationId,
                       Guid? parentMeterId,
                       bool includeInCalculations,
                       string? description,
                       DateTimeOffset updatedAtUtc,
                       bool measuresWholeSupply = false)
    {
        EnsureMaySupply(measuresWholeSupply, utilityType, parentMeterId, includeInCalculations);
        var before = Settings();
        MeasuresWholeSupply = measuresWholeSupply;
        Name = NormalizeRequired(name, nameof(name));
        UtilityType = utilityType;
        SourceDeviceId = sourceDeviceId == Guid.Empty ? throw new ArgumentException("Source device id is required.", nameof(sourceDeviceId)) : sourceDeviceId;
        SourceProperty = NormalizeRequired(sourceProperty, nameof(sourceProperty));
        Unit = NormalizeRequired(unit, nameof(unit));
        MeasurementKind = measurementKind;
        LocationId = locationId;
        ParentMeterId = parentMeterId;
        IncludeInCalculations = includeInCalculations;
        Description = NormalizeOptional(description);
        if (Settings() != before)
        {
            UpdatedAtUtc = updatedAtUtc;
        }
    }

    private (bool, string, UtilityType, Guid, string, string, MeasurementKind, Guid?, Guid?, bool, string?) Settings() =>
        (MeasuresWholeSupply, Name, UtilityType, SourceDeviceId, SourceProperty, Unit, MeasurementKind, LocationId, ParentMeterId,
            IncludeInCalculations, Description);

    private static void EnsureMaySupply(bool measuresWholeSupply, UtilityType utilityType, Guid? parentMeterId, bool includeInCalculations)
    {
        if (!measuresWholeSupply)
        {
            return;
        }

        var refusal = (utilityType, parentMeterId, includeInCalculations) switch
        {
            (not UtilityType.Electricity, _, _) => "Only an electricity meter can measure the whole supply.",
            (_, not null, _) => "A meter behind another meter cannot measure the whole supply. Set its parent meter to None, or clear \"Measures the whole supply\".",
            (_, _, false) => "A meter left out of calculations cannot measure the whole supply. Turn on \"Include in calculations\", or clear \"Measures the whole supply\".",
            _ => null,
        };
        if (refusal is not null)
        {
            throw new ArgumentException(refusal);
        }
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class TariffPlan
{
    private readonly List<TariffVariable> variables = [];
    private readonly List<TariffComponent> components = [];

    private TariffPlan()
    {
    }

    public TariffPlan(Guid id,
                      string name,
                      UtilityType utilityType,
                      string currency,
                      DateTimeOffset? validFrom,
                      DateTimeOffset? validTo,
                      int billingPeriodStartDay,
                      TariffMode mode,
                      DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Tariff plan id is required.", nameof(id)) : id;
        Name = NormalizeRequired(name, nameof(name));
        UtilityType = utilityType;
        Currency = NormalizeRequired(currency, nameof(currency));
        ValidFrom = validFrom;
        ValidTo = validTo;
        BillingPeriodStartDay = billingPeriodStartDay < 1 || billingPeriodStartDay > 28 
            ? throw new ArgumentException("Billing period start day must be between 1 and 28.", nameof(billingPeriodStartDay)) 
            : billingPeriodStartDay;
        Mode = mode;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = null!;
    public UtilityType UtilityType { get; private set; }
    public string Currency { get; private set; } = null!;
    public DateTimeOffset? ValidFrom { get; private set; }
    public DateTimeOffset? ValidTo { get; private set; }
    public int BillingPeriodStartDay { get; private set; }
    public TariffMode Mode { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public TariffFormula? Formula { get; private set; }
    public IReadOnlyCollection<TariffVariable> Variables => variables;
    public IReadOnlyCollection<TariffComponent> Components => components;

    public void SetFormula(TariffFormula formula)
    {
        Formula = formula;
    }

    public void AddVariable(TariffVariable variable)
    {
        variables.Add(variable);
    }

    public void AddComponent(TariffComponent component)
    {
        components.Add(component);
    }

    public void Update(string name,
                       UtilityType utilityType,
                       string currency,
                       DateTimeOffset? validFrom,
                       DateTimeOffset? validTo,
                       int billingPeriodStartDay,
                       TariffMode mode,
                       DateTimeOffset updatedAtUtc)
    {
        Name = NormalizeRequired(name, nameof(name));
        UtilityType = utilityType;
        Currency = NormalizeRequired(currency, nameof(currency));
        ValidFrom = validFrom;
        ValidTo = validTo;
        BillingPeriodStartDay = billingPeriodStartDay < 1 || billingPeriodStartDay > 28 
            ? throw new ArgumentException("Billing period start day must be between 1 and 28.", nameof(billingPeriodStartDay)) 
            : billingPeriodStartDay;
        Mode = mode;
        UpdatedAtUtc = updatedAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class TariffVariable
{
    private readonly List<ScheduledCoefficientRule> rules = [];

    private TariffVariable()
    {
    }

    public TariffVariable(Guid id,
                          Guid tariffPlanId,
                          string name,
                          TariffVariableKind kind,
                          string? unit,
                          double? constantValue,
                          string? mappingConfigJson)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Tariff variable id is required.", nameof(id)) : id;
        TariffPlanId = tariffPlanId == Guid.Empty ? throw new ArgumentException("Tariff plan id is required.", nameof(tariffPlanId)) : tariffPlanId;
        Name = NormalizeRequired(name, nameof(name));
        Kind = kind;
        Unit = NormalizeOptional(unit);
        ConstantValue = constantValue;
        MappingConfigJson = mappingConfigJson;
    }

    public Guid Id { get; private set; }
    public Guid TariffPlanId { get; private set; }
    public TariffPlan TariffPlan { get; private set; } = null!;
    public string Name { get; private set; } = null!;
    public TariffVariableKind Kind { get; private set; }
    public string? Unit { get; private set; }
    public double? ConstantValue { get; private set; }
    public string? MappingConfigJson { get; private set; }

    public IReadOnlyCollection<ScheduledCoefficientRule> Rules => rules;

    public void AddRule(ScheduledCoefficientRule rule)
    {
        rules.Add(rule);
    }

    public void Update(string name,
                       TariffVariableKind kind,
                       string? unit,
                       double? constantValue,
                       string? mappingConfigJson)
    {
        Name = NormalizeRequired(name, nameof(name));
        Kind = kind;
        Unit = NormalizeOptional(unit);
        ConstantValue = constantValue;
        MappingConfigJson = mappingConfigJson;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class TariffFormula
{
    private TariffFormula()
    {
    }

    public TariffFormula(Guid id,
                         Guid tariffPlanId,
                         string variableCostExpression,
                         string fixedCostExpression)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Tariff formula id is required.", nameof(id)) : id;
        TariffPlanId = tariffPlanId == Guid.Empty ? throw new ArgumentException("Tariff plan id is required.", nameof(tariffPlanId)) : tariffPlanId;
        VariableCostExpression = NormalizeRequired(variableCostExpression, nameof(variableCostExpression));
        FixedCostExpression = NormalizeRequired(fixedCostExpression, nameof(fixedCostExpression));
    }

    public Guid Id { get; private set; }
    public Guid TariffPlanId { get; private set; }
    public TariffPlan TariffPlan { get; private set; } = null!;
    public string VariableCostExpression { get; private set; } = null!;
    public string FixedCostExpression { get; private set; } = null!;

    public void Update(string variableCostExpression, string fixedCostExpression)
    {
        VariableCostExpression = NormalizeRequired(variableCostExpression, nameof(variableCostExpression));
        FixedCostExpression = NormalizeRequired(fixedCostExpression, nameof(fixedCostExpression));
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class TariffComponent
{
    private TariffComponent()
    {
    }

    public TariffComponent(Guid id,
                           Guid tariffPlanId,
                           string name,
                           TariffComponentType componentType,
                           string? usageVariableName,
                           string? rateVariableName,
                           double? fixedValue,
                           string? unit)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Tariff component id is required.", nameof(id)) : id;
        TariffPlanId = tariffPlanId == Guid.Empty ? throw new ArgumentException("Tariff plan id is required.", nameof(tariffPlanId)) : tariffPlanId;
        Name = NormalizeRequired(name, nameof(name));
        ComponentType = componentType;
        UsageVariableName = NormalizeOptional(usageVariableName);
        RateVariableName = NormalizeOptional(rateVariableName);
        FixedValue = fixedValue;
        Unit = NormalizeOptional(unit);
    }

    public Guid Id { get; private set; }
    public Guid TariffPlanId { get; private set; }
    public TariffPlan TariffPlan { get; private set; } = null!;
    public string Name { get; private set; } = null!;
    public TariffComponentType ComponentType { get; private set; }
    public string? UsageVariableName { get; private set; }
    public string? RateVariableName { get; private set; }
    public double? FixedValue { get; private set; }
    public string? Unit { get; private set; }

    public void Update(string name,
                       TariffComponentType componentType,
                       string? usageVariableName,
                       string? rateVariableName,
                       double? fixedValue,
                       string? unit)
    {
        Name = NormalizeRequired(name, nameof(name));
        ComponentType = componentType;
        UsageVariableName = NormalizeOptional(usageVariableName);
        RateVariableName = NormalizeOptional(rateVariableName);
        FixedValue = fixedValue;
        Unit = NormalizeOptional(unit);
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class ScheduledCoefficientRule
{
    private ScheduledCoefficientRule()
    {
    }

    public ScheduledCoefficientRule(Guid id,
                                   Guid tariffVariableId,
                                   int priority,
                                   byte daysOfWeek,
                                   TimeOnly startTime,
                                   TimeOnly endTime,
                                   double value,
                                   DateOnly? validFrom,
                                   DateOnly? validTo)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Scheduled coefficient rule id is required.", nameof(id)) : id;
        TariffVariableId = tariffVariableId == Guid.Empty ? throw new ArgumentException("Tariff variable id is required.", nameof(tariffVariableId)) : tariffVariableId;
        Priority = priority;
        DaysOfWeek = daysOfWeek;
        StartTime = startTime;
        EndTime = endTime;
        Value = value;
        ValidFrom = validFrom;
        ValidTo = validTo;
    }

    public Guid Id { get; private set; }
    public Guid TariffVariableId { get; private set; }
    public TariffVariable TariffVariable { get; private set; } = null!;
    public int Priority { get; private set; }
    public byte DaysOfWeek { get; private set; }
    public TimeOnly StartTime { get; private set; }
    public TimeOnly EndTime { get; private set; }
    public double Value { get; private set; }
    public DateOnly? ValidFrom { get; private set; }
    public DateOnly? ValidTo { get; private set; }

    public void Update(int priority,
                       byte daysOfWeek,
                       TimeOnly startTime,
                       TimeOnly endTime,
                       double value,
                       DateOnly? validFrom,
                       DateOnly? validTo)
    {
        Priority = priority;
        DaysOfWeek = daysOfWeek;
        StartTime = startTime;
        EndTime = endTime;
        Value = value;
        ValidFrom = validFrom;
        ValidTo = validTo;
    }
}
