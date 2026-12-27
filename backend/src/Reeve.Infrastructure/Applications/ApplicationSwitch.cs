using Reeve.Application.Configuration;

namespace Reeve.Infrastructure.Applications;

public static class ApplicationSwitch
{
    public static CapabilitySwitch Of(string applicationTypeId) =>
        string.Equals(applicationTypeId, PluginPoolApplication.TypeId, StringComparison.Ordinal)
            ? CapabilitySwitches.PluginInstall
            : CapabilitySwitches.WorkloadOperations;
}
