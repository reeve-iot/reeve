using System.Text.Json;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal static class CarriedValues
{
    public static Dictionary<string, JsonElement> ToElements(IReadOnlyDictionary<string, object?> values, string noun)
    {
        var elements = new Dictionary<string, JsonElement>(values.Count, StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            try
            {
                elements[key] = PluginValues.ToElement(value);
            }
            catch (PoolCallException exception) when (exception.Code == PluginCallCodes.ValueNotCarried)
            {
                throw new PoolCallException(
                    PluginCallCodes.ValueNotCarried,
                    PoolCallLimits.CutMessage($"The {noun} '{PoolCallLimits.CutTo(key, PoolCallLimits.MaxErrorDataKeyLength)}' of type {value?.GetType().FullName} cannot be carried as JSON."));
            }
        }

        return elements;
    }
}
