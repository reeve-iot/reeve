using System.Runtime.CompilerServices;
using System.Text.Json;
using Reeve.PluginHost.Facade;

namespace Reeve.Tests.Shared;

internal static class PluginValuesByReflection
{
    [ModuleInitializer]
    internal static void Use() => PluginValues.Options = JsonSerializerOptions.Web;
}
