using System.Text.Json;

namespace Reeve.Infrastructure.Automations.Triggers;

public static class StateChangeComparison
{
    public const string OperatorConfigKey = "operator";

    public const string Equal = "eq";
    public const string NotEqual = "ne";
    public const string GreaterThan = "gt";
    public const string GreaterThanOrEqual = "gte";
    public const string LessThan = "lt";
    public const string LessThanOrEqual = "lte";

    private static readonly string[] Operators =
        [Equal, NotEqual, GreaterThan, GreaterThanOrEqual, LessThan, LessThanOrEqual];

    private static readonly string[] NumericOperators =
        [GreaterThan, GreaterThanOrEqual, LessThan, LessThanOrEqual];

    public static IReadOnlyList<string> SupportedOperators => Operators;

    public static bool IsNumeric(string @operator) =>
        Array.Exists(NumericOperators, candidate => string.Equals(candidate, @operator, StringComparison.Ordinal));

    public static bool TryResolveOperator(string? raw, out string @operator)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            @operator = Equal;
            return true;
        }

        var trimmed = raw.Trim();
        foreach (var candidate in Operators)
        {
            if (string.Equals(trimmed, candidate, StringComparison.OrdinalIgnoreCase))
            {
                @operator = candidate;
                return true;
            }
        }

        @operator = Equal;
        return false;
    }

    public static bool Satisfies(string @operator, string? value, StateChangeValue target)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (string.Equals(@operator, Equal, StringComparison.Ordinal))
        {
            return SameValue(value, target);
        }

        if (string.Equals(@operator, NotEqual, StringComparison.Ordinal))
        {
            return !SameValue(value, target);
        }

        if (!StateChangeValue.TryParseNumber(value, out var left) || target.Magnitude is not { } right)
        {
            return false;
        }

        return @operator switch
        {
            GreaterThan => left > right,
            GreaterThanOrEqual => left >= right,
            LessThan => left < right,
            LessThanOrEqual => left <= right,
            _ => false,
        };
    }

    internal static string? DescribeConfigurationRefusal(IReadOnlyDictionary<string, JsonElement>? config) =>
        DescribeConfigurationRefusal(
            TriggerConfigJson.Text(config, OperatorConfigKey), TriggerConfigJson.Text(config, "fromValue"));

    public static string? DescribeConfigurationRefusal(string? rawOperator, string? fromValue)
    {
        if (!TryResolveOperator(rawOperator, out var @operator))
        {
            return $"Trigger 'StateChange' has an unrecognised operator '{rawOperator}'. "
                + $"Supported operators are {string.Join(", ", Operators)}.";
        }

        if (!string.IsNullOrWhiteSpace(fromValue) && !string.Equals(@operator, Equal, StringComparison.Ordinal))
        {
            return $"Trigger 'StateChange' cannot combine operator '{@operator}' with 'fromValue': "
                + "an X -> Y transition is an equality on both ends. Drop one of the two.";
        }

        return null;
    }

    public static bool SameValue(string? value, StateChangeValue target)
    {
        if (string.Equals(value, target.Raw, StringComparison.Ordinal))
        {
            return true;
        }

        if (value is null || target.Raw is null)
        {
            return false;
        }

        if (target.Number is { } number)
        {
            return StateChangeValue.ReadNumber(value, target.Form) is { } observed && observed.Equals(number);
        }

        return target.Text is { } text
            && StateChangeValue.TryDecodeJsonString(value, out var decoded)
            && string.Equals(decoded, text, StringComparison.Ordinal);
    }
}
