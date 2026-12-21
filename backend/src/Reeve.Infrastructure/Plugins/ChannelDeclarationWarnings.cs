using System.Text.Json;
using Microsoft.Extensions.Logging;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using CapabilityAvailabilityDescriptor = Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor;
using CapabilityKind = Reeve.Contracts.Devices.Canonical.CapabilityKind;
using DeclaredChannelNumbersHelper = Reeve.Contracts.Devices.Canonical.DeclaredChannelNumbersHelper;

namespace Reeve.Infrastructure.Plugins;

internal sealed class ChannelDeclarationWarnings(Guid instanceId, ILogger logger)
{
    private readonly UndeclaredChannelWarningLog _undeclaredChannelWarningLog = new();

    internal void LogUndeclaredStateChannels(
        Guid sourceId,
        CanonicalContracts.CanonicalDevice? state,
        CapabilityAvailabilityDescriptor? descriptor)
    {
        var (key, numbers) = state switch
        {
            CanonicalContracts.SwitchDevice device => ("switch.channels", device.Channels.Select(channel => channel.Index)),
            CanonicalContracts.OutletDevice device => ("outlet.channels", device.Channels.Select(channel => channel.Index)),
            CanonicalContracts.ApplianceDevice device => ("appliance.channels", (device.Channels ?? []).Select(channel => channel.Index)),
            CanonicalContracts.SceneControllerDevice device => ("scenecontroller.channels", (device.Buttons ?? Array.Empty<CanonicalContracts.ButtonChannel>()).Select(channel => channel.Index)),
            _ => (null, Enumerable.Empty<int>()),
        };
        if (key is null) return;
        var descriptorIdentity = SerializeChannelWarningDescriptor(descriptor);
        var declared = descriptor?.Capabilities.FirstOrDefault(capability =>
            capability.Kind == CapabilityKind.Channel && string.Equals(capability.Key, key, StringComparison.Ordinal));
        var declaredNumbers = declared is null
            ? (IReadOnlySet<int>)new HashSet<int>()
            : DeclaredChannelNumbersHelper.GetDeclaredNumbers(declared) ?? new HashSet<int>();
        foreach (var number in numbers.Where(number => !declaredNumbers.Contains(number)))
        {
            _undeclaredChannelWarningLog.LogIfNew(sourceId.ToString(), descriptorIdentity, $"state:{key}:{number}",
                () => logger.LogWarning("Channel state anomaly for source {SourceId}, capability {CapabilityKey}: state number {ChannelNumber} is not declared by its descriptor and is ignored.",
                    sourceId, key, number));
        }
    }

    internal void LogInvalidChannelDeclaration(string sourceId, CapabilityAvailabilityDescriptor descriptor,
        string capabilityKey, string reason)
    {
        _undeclaredChannelWarningLog.LogIfNew(sourceId, SerializeChannelWarningDescriptor(descriptor),
            $"invalid:{capabilityKey}",
            () => logger.LogWarning("Plugin instance {InstanceId}: rejected invalid channel declaration for source {SourceId}, capability {CapabilityKey}: {Reason}.",
                instanceId, sourceId, capabilityKey, reason));
    }

    private static string SerializeChannelWarningDescriptor(CapabilityAvailabilityDescriptor? descriptor) =>
        descriptor is null ? string.Empty : JsonSerializer.Serialize(descriptor,
            Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options);
}
