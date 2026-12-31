using System.Text.Json;
using Reeve.Application.Automations;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

internal sealed record HelperDeviceReading(
    IReadOnlyCollection<string> DeclaredKeys,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> Values,
    JsonElement? Raw)
{
    internal static HelperDeviceReading Of(LogicalDevice device)
    {
        var active = device.CurrentState;
        return From(
            device.Sources.Select(source =>
                CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(source.CurrentState?.CapabilityDescriptorJson)),
            CanonicalDeviceStateReader.Read(device),
            CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(active?.CapabilityDescriptorJson),
            active?.RawPayloadJson?.RootElement.Clone());
    }

    internal static HelperDeviceReading From(
        IEnumerable<CapabilityAvailabilityDescriptor?> sourceDescriptors,
        CanonicalDeviceState? state,
        CapabilityAvailabilityDescriptor? activeDescriptor,
        JsonElement? raw)
    {
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var descriptor in sourceDescriptors)
        {
            foreach (var capability in descriptor?.Capabilities ?? [])
                declared.Add(capability.Key);
        }

        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> values = state is null
            ? new Dictionary<string, CanonicalCapabilityStateValue?>()
            : CanonicalDeviceStateMap.Build(state, activeDescriptor);

        return new HelperDeviceReading(declared, values, raw);
    }

    internal static IReadOnlyDictionary<string, HelperDeviceReading> ByLiveName(IEnumerable<LogicalDevice> devices)
    {
        var live = devices.Where(device => !device.IsRetired).ToList();
        var lookup = new HelperNameLookup(live.Select(device => (device.Id, device.FriendlyName)), []);
        return live
            .Where(device => lookup.Find(new HelperReference.Device(device.FriendlyName)) is HelperTarget.Found found
                             && found.Id == device.Id)
            .ToDictionary(device => device.FriendlyName, Of, StringComparer.Ordinal);
    }
}

internal static class HelperDeviceNamespaces
{
    internal static ExpressionNamespaceBinding Device(IReadOnlyDictionary<string, HelperDeviceReading> readings)
    {
        var namespaceResolver = new DeviceResolver(readings);
        return new ExpressionNamespaceBinding(namespaceResolver, DeviceResolver.KeySegments, namespaceResolver);
    }

    internal static ExpressionNamespaceBinding Raw(IReadOnlyDictionary<string, HelperDeviceReading> readings)
    {
        var namespaceResolver = new RawResolver(readings);
        return new ExpressionNamespaceBinding(namespaceResolver, RawResolver.KeySegments, namespaceResolver);
    }

    internal static bool CanBeNamed(string deviceName)
    {
        var expression = "jsonPathText(${deviceRaw." + deviceName + "}, \"$.name\", \"String\")";
        var readings = new Dictionary<string, HelperDeviceReading>(StringComparer.Ordinal)
        {
            [deviceName] = new([], new Dictionary<string, CanonicalCapabilityStateValue?>(), null),
        };
        var scope = HelperEvaluationContextBuilder.TypingScope(
            new Dictionary<HelperPath, NamespacePathCheckAnswer>(), readings);
        return ExpressionTyper.Type(expression, scope).Tree is not null
            && HelperDependencyKeys.DeviceNames(ExpressionDependencyWalker.Instance.DependenciesFromSource(expression))
                .SetEquals([deviceName]);
    }

    private sealed class DeviceResolver(IReadOnlyDictionary<string, HelperDeviceReading> readings)
        : IExpressionNamespaceResolver, IExpressionNamespaceStaticCheck
    {
        internal const int KeySegments = 3;

        public string Namespace => "device";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) =>
            Declared(segments, out _, out var term) ? new NamespacePathCheckAnswer(NamespacePathCheck.Yes, term) : NamespacePathCheckAnswer.No;

        public ResolveResult Resolve(string[] segments) =>
            Declared(segments, out var reading, out _)
            && reading.Values.TryGetValue($"{segments[1]}.{segments[2]}", out var held)
            && PropertyValues.TryToClr(held, out var value)
                ? ResolveResult.Resolved(value)
                : ResolveResult.Failed();

        private bool Declared(IReadOnlyList<string> segments, out HelperDeviceReading reading, out string? term)
        {
            reading = null!;
            term = null;
            if (segments.Count != KeySegments || !readings.TryGetValue(segments[0], out var found))
                return false;
            var key = $"{segments[1]}.{segments[2]}";
            term = PropertyTargets.TryResolveKey(key, out var entry) ? entry.Term : null;
            reading = found;
            return term is not null && found.DeclaredKeys.Contains(key);
        }
    }

    private sealed class RawResolver(IReadOnlyDictionary<string, HelperDeviceReading> readings)
        : IExpressionNamespaceResolver, IExpressionNamespaceStaticCheck
    {
        internal const int KeySegments = 1;

        public string Namespace => "deviceRaw";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) =>
            segments.Count == KeySegments && readings.ContainsKey(segments[0])
                ? new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Json?")
                : NamespacePathCheckAnswer.No;

        public ResolveResult Resolve(string[] segments)
        {
            if (!readings.TryGetValue(segments[0], out var reading))
                return ResolveResult.Failed();
            return ResolveResult.Resolved(reading.Raw is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } raw ? raw : null);
        }
    }
}
