using System.Text.Json;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginManifestDeclaration
{
    public static PluginDeclarationReading Read(JsonElement manifest, bool native, string pluginTypeId) =>
        ManifestDeclarationReader.Read(manifest, native, pluginTypeId, PluginManifestValidator.ValidateDeclared);
}
