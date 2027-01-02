namespace Reeve.Application.Utility;

public sealed class UtilityMeterNotFoundException(Guid meterId) : Exception($"Utility meter '{meterId}' was not found.")
{
    public Guid MeterId { get; } = meterId;
}

public sealed class TariffPlanNotFoundException(Guid planId) : Exception($"Tariff plan '{planId}' was not found.")
{
    public Guid PlanId { get; } = planId;
}

public sealed class TariffVariableNotFoundException(Guid variableId) : Exception($"Tariff variable '{variableId}' was not found.")
{
    public Guid VariableId { get; } = variableId;
}

public sealed class TariffComponentNotFoundException(Guid componentId) : Exception($"Tariff component '{componentId}' was not found.")
{
    public Guid ComponentId { get; } = componentId;
}

public sealed class TariffFormulaNotFoundException(Guid planId) : Exception($"Tariff formula for plan '{planId}' was not found.")
{
    public Guid PlanId { get; } = planId;
}

public sealed class ScheduledCoefficientRuleNotFoundException(Guid ruleId) : Exception($"Scheduled coefficient rule '{ruleId}' was not found.")
{
    public Guid RuleId { get; } = ruleId;
}

public sealed class FormulaValidationException(string message) : Exception(message);

public sealed class MissingVariableMappingException(string variableName) : Exception($"Variable '{variableName}' has no mapping configured.")
{
    public string VariableName { get; } = variableName;
}

public sealed class FormulaEvaluationException(string message) : Exception(message);

public sealed class MissingScheduledCoefficientValueException(string variableName) : Exception($"No scheduled coefficient value resolved for variable '{variableName}' and no default value is configured.")
{
    public string VariableName { get; } = variableName;
}

public sealed class UtilityMeterSourceBeingDeletedException(Guid deviceId, IReadOnlyList<string> instanceNames)
    : Exception($"The device is being removed with {Naming(instanceNames)}, so a utility meter cannot read from it. Pick another device.")
{
    public const string Reason = "source_device_being_removed";

    private static string Naming(IReadOnlyList<string> instanceNames) => instanceNames.Count switch
    {
        0 => "a deleted plugin instance",
        1 => $"plugin instance '{instanceNames[0]}'",
        _ => $"plugin instances {string.Join(", ", instanceNames.Select(name => $"'{name}'"))}",
    };

    public Guid DeviceId { get; } = deviceId;
}

public static class MeterSourceRefusal
{
    public static string Explain(string refused, string source, IReadOnlyList<string> meterNames)
    {
        var names = string.Join(", ", meterNames.Select(name => $"'{name}'"));
        return meterNames.Count == 1
            ? $"{refused} was not deleted: utility meter {names} reads from {source}. Point the meter at another device or delete it first."
            : $"{refused} was not deleted: utility meters {names} read from {source}. Point the meters at another device or delete them first.";
    }
}
