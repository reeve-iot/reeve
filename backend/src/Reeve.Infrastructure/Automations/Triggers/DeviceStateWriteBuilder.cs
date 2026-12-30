using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public static class DeviceStateWriteBuilder
{
    public static DeviceStateWrite? For(
        bool fromActiveSource,
        Guid deviceSourceId,
        long version,
        bool reportedCanonicalState,
        string? replacedTypedStateJson,
        CapabilityAvailabilityDescriptor? descriptor,
        bool switchedTheActiveSource = false)
    {
        if (!fromActiveSource) return null;

        return new DeviceStateWrite(
            deviceSourceId,
            version,
            reportedCanonicalState && replacedTypedStateJson is not null
                ? CanonicalCapabilityValueReader.ReaderOfTypedState(replacedTypedStateJson, descriptor)
                : null)
        {
            SwitchedTheActiveSource = switchedTheActiveSource,
        };
    }
}
