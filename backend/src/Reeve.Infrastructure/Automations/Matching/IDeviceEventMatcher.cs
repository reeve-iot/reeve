using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Matching;

internal interface IDeviceEventMatcher
{
    string? ConfigurationWarning => null;

    TriggerMatch? Match(DeviceEventSnapshot report);
}
