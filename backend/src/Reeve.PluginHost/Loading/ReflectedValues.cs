using System.Runtime.CompilerServices;
using System.Text.Json;
using Reeve.PluginHost.Facade;

namespace Reeve.PluginHost.Loading;

internal static class ReflectedValues
{
    [ModuleInitializer]
    internal static void Use() => PluginValues.Options = JsonSerializerOptions.Web;
}
