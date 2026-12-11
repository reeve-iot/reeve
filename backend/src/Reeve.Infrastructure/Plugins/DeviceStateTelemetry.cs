using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Domain.Entities;
using CanonicalCapabilityStateValue = Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using CapabilityAvailabilityDescriptor = Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor;
using CapabilityKind = Reeve.Contracts.Devices.Canonical.CapabilityKind;

namespace Reeve.Infrastructure.Plugins;

internal sealed class DeviceStateTelemetry(Guid instanceId, ILogger logger)
{
    private static readonly Dictionary<string, string> MetricUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["battery"] = "%",
        ["humidity"] = "%",
        ["temperature"] = "°C",
        ["local_temperature"] = "°C",
        ["occupied_heating_setpoint"] = "°C",
        ["power"] = "W",
        ["energy"] = "kWh",
        ["voltage"] = "V",
        ["current"] = "A",
        ["linkquality"] = "lqi"
    };

    private static readonly FrozenDictionary<CanonicalDeviceType, FrozenDictionary<string, string>> CatalogNumberUnits =
        CanonicalCapabilityCatalog.All.ToFrozenDictionary(
            entry => entry.Key,
            entry => entry.Value
                .Where(e => e.Kind == CapabilityKind.Number && e.Unit is not null)
                .GroupBy(e => e.Key, StringComparer.Ordinal)
                .ToFrozenDictionary(g => g.Key, g => g.First().Unit!, StringComparer.Ordinal));

    internal void CollectRawTelemetry(List<TelemetryReading> readings, StateReadingOrigin origin, string reportedSourceId, JsonElement? stateElement)
    {
        foreach (var metric in ExtractScalarValues(stateElement).Values)
        {
            if (metric.MetricName.Length > TelemetrySample.MaxMetricNameLength)
            {
                logger.LogWarning(
                    "Plugin instance {InstanceId}: device {DeviceSourceId} reported a metric name of {Length} characters, longer than the {Max} the telemetry column holds; that sample was dropped and the rest of the batch kept. A metric name is the series key, so it cannot be shortened without merging two series into one.",
                    instanceId, reportedSourceId, metric.MetricName.Length, TelemetrySample.MaxMetricNameLength);
                continue;
            }

            readings.Add(new TelemetryReading(
                new TelemetrySeriesKey(origin.DeviceSourceId, metric.MetricName),
                origin.LogicalDeviceId,
                metric switch
                {
                    { NumericValue: not null } => TelemetryValueKind.Number,
                    { BoolValue: not null } => TelemetryValueKind.Bool,
                    _ => TelemetryValueKind.Text,
                },
                metric.ComparableValue,
                metric.NumericValue,
                metric.TextValue,
                metric.BoolValue,
                metric.Unit,
                origin.CapturedAtUtc,
                origin.SourceObservedAtUtc));
        }
    }

    internal static void CollectCanonicalTelemetry(
        List<TelemetryReading> readings,
        StateReadingOrigin origin,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalStateMap,
        CapabilityAvailabilityDescriptor? descriptor,
        CanonicalDeviceType deviceType,
        IReadOnlySet<string>? reportedKeys)
    {
        var descriptorUnits = descriptor?.Capabilities
            .Where(c => c.Kind == CapabilityKind.Number && c.Unit is not null)
            .GroupBy(c => c.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Unit, StringComparer.Ordinal);

        CatalogNumberUnits.TryGetValue(deviceType, out var catalogUnits);

        foreach (var (key, value) in canonicalStateMap)
        {
            if (value is not { Kind: CapabilityKind.Number, Number: { } numericValue })
            {
                continue;
            }

            string? unit = null;
            if (descriptorUnits is not null && descriptorUnits.TryGetValue(key, out var descriptorUnit))
            {
                unit = descriptorUnit;
            }
            else if (catalogUnits is not null && catalogUnits.TryGetValue(key, out var catalogUnit))
            {
                unit = catalogUnit;
            }

            readings.Add(new TelemetryReading(
                new TelemetrySeriesKey(origin.DeviceSourceId, key),
                origin.LogicalDeviceId,
                TelemetryValueKind.Number,
                numericValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                numericValue,
                null,
                null,
                unit,
                origin.CapturedAtUtc,
                origin.SourceObservedAtUtc,
                reportedKeys?.Contains(key) == true));
        }
    }

    internal void WarnIfTextShortened(TelemetryReading reading)
    {
        if (reading.TextValue is { Length: > TelemetrySample.MaxTextValueLength } value)
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: device source {DeviceSourceId} reported {MetricName} as {Length} characters, longer than the {Max} the telemetry column holds; the value was truncated so the sample and its batch neighbours could be written.",
                instanceId, reading.Series.DeviceSourceId, reading.Series.MetricName, value.Length, TelemetrySample.MaxTextValueLength);
        }
    }

    private static Dictionary<string, MetricValue> ExtractScalarValues(JsonElement? element)
    {
        var result = new Dictionary<string, MetricValue>(StringComparer.OrdinalIgnoreCase);

        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in element.Value.EnumerateObject())
        {
            var name = NormalizeMetricName(property.Name);
            var unit = MetricUnits.TryGetValue(name, out var knownUnit) ? knownUnit : null;
            var metric = NormalizeMetricValue(name, property.Value, unit);
            if (metric is not null)
            {
                result[name] = metric;
            }
        }

        return result;
    }

    private static MetricValue? NormalizeMetricValue(string name, JsonElement value, string? unit)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var numeric) =>
                new MetricValue(name, numeric, null, null, unit, numeric.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            JsonValueKind.String when value.GetString() is { } s && !string.IsNullOrWhiteSpace(s) =>
                new MetricValue(name, null, s.Trim(), null, unit, s.Trim()),
            JsonValueKind.True => new MetricValue(name, null, null, true, unit, "true"),
            JsonValueKind.False => new MetricValue(name, null, null, false, unit, "false"),
            _ => null
        };
    }

    private static string NormalizeMetricName(string name) =>
        name.Trim().ToLowerInvariant().Replace(' ', '_');

    internal readonly record struct StateReadingOrigin(
        Guid LogicalDeviceId, Guid DeviceSourceId, DateTimeOffset CapturedAtUtc, DateTimeOffset? SourceObservedAtUtc);

    private sealed record MetricValue(
        string MetricName,
        double? NumericValue,
        string? TextValue,
        bool? BoolValue,
        string? Unit,
        string ComparableValue);
}
