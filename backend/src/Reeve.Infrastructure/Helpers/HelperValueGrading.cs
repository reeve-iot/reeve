using System.Globalization;
using System.Text.Json;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Helpers;

internal static class HelperValueGrading
{
    private const long MinInstantEpochSeconds = 0;
    private const long MaxInstantEpochSeconds = 253402300799;

    public static string ValidateAndCoerceValue(HelperType type, string valueJson, string configJson)
    {
        if (string.IsNullOrWhiteSpace(valueJson))
            throw new HelperInvalidValueDomainException("Helper value is required.");

        switch (type)
        {
            case HelperType.Boolean:
                return CoerceBooleanValue(valueJson);
            case HelperType.Number:
                return CoerceNumberValue(valueJson, configJson);
            case HelperType.Counter:
                return CoerceCounterValue(valueJson, configJson);
            case HelperType.DateTime:
                return CoerceInstantToEpochSeconds(valueJson);
            default:
                return valueJson;
        }
    }

    public static string Increment(string valueJson, long delta, string configJson) =>
        ApplyCounterDelta(ParseCounterValue(valueJson), delta, ParseCounterConfig(configJson))
            .ToString(CultureInfo.InvariantCulture);

    private static string CoerceBooleanValue(string valueJson)
    {
        using var doc = ParseJsonOrThrow(valueJson);
        if (doc.RootElement.ValueKind is JsonValueKind.True) return "true";
        if (doc.RootElement.ValueKind is JsonValueKind.False) return "false";
        throw new HelperInvalidValueDomainException("Boolean helper accepts only true or false (received " + valueJson + ").");
    }

    private static string CoerceNumberValue(string valueJson, string configJson)
    {
        using var doc = ParseJsonOrThrow(valueJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Number || !doc.RootElement.TryGetDouble(out var n))
            throw new HelperInvalidValueDomainException("Number helper requires a numeric value.");
        if (!double.IsFinite(n))
            throw new HelperInvalidValueDomainException("Number helper requires a finite numeric value.");
        var config = ParseNumberConfig(configJson);
        if (config.Min.HasValue && n < config.Min.Value)
            throw new HelperInvalidValueDomainException("value_out_of_range: value below min.");
        if (config.Max.HasValue && n > config.Max.Value)
            throw new HelperInvalidValueDomainException("value_out_of_range: value above max.");
        return n.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string CoerceCounterValue(string valueJson, string configJson)
    {
        using var doc = ParseJsonOrThrow(valueJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Number || !doc.RootElement.TryGetInt64(out var n))
            throw new HelperInvalidValueDomainException("Counter helper requires an integer value.");
        var config = ParseCounterConfig(configJson);
        if (config.Min.HasValue && n < config.Min.Value)
            throw new HelperInvalidValueDomainException("value_out_of_range: value below min.");
        if (config.Max.HasValue && n > config.Max.Value)
            throw new HelperInvalidValueDomainException("value_out_of_range: value above max.");
        return n.ToString(CultureInfo.InvariantCulture);
    }

    private static string CoerceInstantToEpochSeconds(string valueJson)
    {
        using var doc = ParseJsonOrThrow(valueJson);
        var root = doc.RootElement;

        long epochSeconds;
        switch (root.ValueKind)
        {
            case JsonValueKind.Number:
                if (!root.TryGetInt64(out epochSeconds))
                    throw new HelperInvalidValueDomainException(
                        "DateTime helper requires whole Unix seconds, not a fractional or out-of-range number.");
                break;

            case JsonValueKind.String:
                var text = root.GetString();
                if (!DateTimeOffset.TryParse(
                        text,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                        out var parsed))
                {
                    throw new HelperInvalidValueDomainException(
                        "DateTime helper requires Unix seconds or an ISO-8601 timestamp.");
                }
                epochSeconds = parsed.ToUnixTimeSeconds();
                break;

            default:
                throw new HelperInvalidValueDomainException(
                    "DateTime helper requires Unix seconds or an ISO-8601 timestamp.");
        }

        if (epochSeconds < MinInstantEpochSeconds || epochSeconds > MaxInstantEpochSeconds)
            throw new HelperInvalidValueDomainException(
                "value_out_of_range: DateTime helper must fall between 1970-01-01 and 9999-12-31 UTC.");

        return epochSeconds.ToString(CultureInfo.InvariantCulture);
    }

    private static JsonDocument ParseJsonOrThrow(string json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException)
        {
            throw new HelperInvalidValueDomainException("Helper value is not valid JSON.");
        }
    }

    private static NumberConfig ParseNumberConfig(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson)) return default;
        using var doc = JsonDocument.Parse(configJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return default;
        double? min = root.TryGetProperty("min", out var minEl) && minEl.ValueKind == JsonValueKind.Number ? minEl.GetDouble() : null;
        double? max = root.TryGetProperty("max", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number ? maxEl.GetDouble() : null;
        return new NumberConfig(min, max);
    }

    private static CounterConfig ParseCounterConfig(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson)) return default;
        using var doc = JsonDocument.Parse(configJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return default;
        long? min = root.TryGetProperty("min", out var minEl) && minEl.ValueKind == JsonValueKind.Number && minEl.TryGetInt64(out var mi) ? mi : null;
        long? max = root.TryGetProperty("max", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number && maxEl.TryGetInt64(out var ma) ? ma : null;
        bool wrap = root.TryGetProperty("wrapAround", out var wrEl) && wrEl.ValueKind == JsonValueKind.True;
        return new CounterConfig(min, max, wrap);
    }

    private static long ParseCounterValue(string valueJson)
    {
        if (string.IsNullOrWhiteSpace(valueJson)) return 0;
        if (long.TryParse(valueJson, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n;
        try
        {
            using var doc = JsonDocument.Parse(valueJson);
            return doc.RootElement.ValueKind == JsonValueKind.Number && doc.RootElement.TryGetInt64(out var fromJson) ? fromJson : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static long ApplyCounterDelta(long current, long delta, CounterConfig config)
    {
        var next = unchecked(current + delta);
        if (config.Min.HasValue || config.Max.HasValue)
        {
            var min = config.Min ?? long.MinValue;
            var max = config.Max ?? long.MaxValue;
            if (config.WrapAround)
            {
                if (max <= min) return current;
                var range = max - min + 1;
                var rel = ((next - min) % range + range) % range;
                next = min + rel;
            }
            else
            {
                if (next < min) next = min;
                if (next > max) next = max;
            }
        }
        return next;
    }

    private readonly record struct NumberConfig(double? Min, double? Max);

    private readonly record struct CounterConfig(long? Min, long? Max, bool WrapAround);
}
