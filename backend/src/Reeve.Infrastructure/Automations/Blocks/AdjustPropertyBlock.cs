using System.Globalization;
using Reeve.Application.Automations;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class AdjustPropertyBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var target = PropertyBlockTargets.ReadTarget(inputs);
        var entry = PropertyBlockTargets.ResolveKey(target);
        if (entry.Kind != CapabilityKind.Number)
            throw new ArgumentException(
                $"Input '{PropertyBlockTargets.TargetInput}' must name a number property; '{entry.Key}' holds a {entry.Term}.");

        var delta = OptionalNumber(inputs, AdjustPropertyBlockFactory.DeltaInput)
            ?? throw new ArgumentException($"Input '{AdjustPropertyBlockFactory.DeltaInput}' is required.");
        var minimum = OptionalNumber(inputs, AdjustPropertyBlockFactory.MinimumInput);
        var maximum = OptionalNumber(inputs, AdjustPropertyBlockFactory.MaximumInput);
        var initial = OptionalNumber(inputs, AdjustPropertyBlockFactory.InitialValueInput);

        var reading = await PropertyBlockTargets.ReadDeviceAsync(target, context, cancellationToken);
        var deviceType = Enum.TryParse<DeviceType>(reading.Device.DeviceType, ignoreCase: true, out var type) ? type : DeviceType.Unknown;
        var declared = DeclaredRange(reading.Device, deviceType, target.Key);
        var low = Narrowest(minimum, declared.Min, Math.Max);
        var high = Narrowest(maximum, declared.Max, Math.Min);
        if (low > high)
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"Minimum {low} is above Maximum {high} for property '{target.Key}'; a given bound only narrows the range the device declares."));

        var recent = (await RecentCommandedValue.ReadAsync(target, context, cancellationToken))?.NumberValue;
        var stored = recent is null ? StoredValue(reading, target) : null;
        var current = recent ?? stored ?? initial
            ?? throw new InvalidOperationException($"Device '{target.DeviceId}' holds no value for property '{target.Key}'.");
        var next = Clamp(current + delta, low, high);

        if (stored is null || !next.Equals(stored))
            await PropertyBlockTargets.SendAsync(
                target, deviceType, DeviceCommandValue.Number(target.Key, next), context, cancellationToken);

        return new Dictionary<string, object?> { [AdjustPropertyBlockFactory.ValueOutput] = next };
    }

    private static double? OptionalNumber(IReadOnlyDictionary<string, object?> inputs, string name) =>
        inputs.GetValueOrDefault(name) switch
        {
            null => null,
            double number when double.IsFinite(number) => number,
            var other => throw new ArgumentException($"Input '{name}' must be a finite Number, not {other}."),
        };

    private static double? StoredValue(PropertyReading reading, PropertyRef target) =>
        PropertyBlockTargets.TryReadValue(reading.State, target.Key, out var value) && value is double number
            ? number
            : null;

    private static double? Narrowest(double? given, double? declared, Func<double, double, double> inner) =>
        given is { } bound && declared is { } limit ? inner(bound, limit) : given ?? declared;

    private static double Clamp(double value, double? low, double? high)
    {
        var raised = low is { } minimum ? Math.Max(value, minimum) : value;
        return high is { } maximum ? Math.Min(raised, maximum) : raised;
    }

    private static (double? Min, double? Max) DeclaredRange(LogicalDevice device, DeviceType deviceType, string key)
    {
        var active = device.Sources.First(source => source.Id == device.ActiveSourceId);
        var descriptor = DeviceProjection.DeserializeAvailabilityDescriptor(active.CurrentState?.CapabilityDescriptorJson);
        if (descriptor is null)
            return (null, null);

        if (ChannelMemberKeys.TryParse(key, out var root, out var index, out var member))
        {
            var channels = descriptor.Capabilities.FirstOrDefault(c => c.Key == ChannelMemberKeys.ListKey(root));
            return channels is not null && CanonicalPropertyKey.TryParseMember(key, out _, out _, out var memberEntry)
                ? CommandValueDomain.NumberRange(memberEntry, ChannelMemberDeclarations.Instance(channels, index, member, key, memberEntry))
                : (null, null);
        }

        var instance = descriptor.Capabilities.FirstOrDefault(c => c.Key == key);
        var catalogEntry = CanonicalCapabilityCatalog.All.GetValueOrDefault(deviceType)?.FirstOrDefault(c => c.Key == key);
        return instance is not null && catalogEntry is not null
            ? CommandValueDomain.NumberRange(catalogEntry, instance)
            : (null, null);
    }
}

public sealed class AdjustPropertyBlockFactory : IWorkflowBlockFactory
{
    public const string DeltaInput = "Delta";
    public const string MinimumInput = "Minimum";
    public const string MaximumInput = "Maximum";
    public const string InitialValueInput = "InitialValue";
    public const string ValueOutput = "Value";

    public string BlockTypeId => "AdjustProperty";
    public string DisplayName => "Adjust Property";
    public string Description => "Raises or lowers one numeric device property (e.g. light.brightness by 5) within its range.";
    public string Category => "Devices";
    public bool IsIdempotent => false;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition(PropertyBlockTargets.TargetInput, "Property", PortValueType.OfDeclaration("Property<Number>"), true),
        new BlockPortDefinition(DeltaInput, "Delta", PortValueType.Number, true),
        new BlockPortDefinition(MinimumInput, "Minimum", PortValueType.OfDeclaration("Number?"), false),
        new BlockPortDefinition(MaximumInput, "Maximum", PortValueType.OfDeclaration("Number?"), false),
        new BlockPortDefinition(InitialValueInput, "Initial value", PortValueType.OfDeclaration("Number?"), false),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition(ValueOutput, "Value", PortValueType.Number, false),
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition(DeltaInput, "Delta", ConfigFieldType.Number, Required: false,
            Description: "How much to add to the property (negative to lower it)."),
        new BlockConfigFieldDefinition(MinimumInput, "Minimum", ConfigFieldType.Number, Required: false,
            Description: "The lowest value to set. It can only narrow the range the device declares."),
        new BlockConfigFieldDefinition(MaximumInput, "Maximum", ConfigFieldType.Number, Required: false,
            Description: "The highest value to set. It can only narrow the range the device declares."),
        new BlockConfigFieldDefinition(InitialValueInput, "Initial value", ConfigFieldType.Number, Required: false,
            Description: "The value to start from when the property holds none and no command was just sent."),
    ];

    public IWorkflowBlockPlugin Create() => new AdjustPropertyBlock();
}
