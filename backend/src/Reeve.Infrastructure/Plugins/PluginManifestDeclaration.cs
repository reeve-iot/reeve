using System.Text.Json;
using Reeve.PluginHost.Protocol.Plugins.Declarations;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginManifestDeclaration
{
    public const string WasmProblem = "A WASM plugin declares nothing in its manifest.";

    public static PluginDeclarationReading Read(JsonElement manifest, bool native, string pluginTypeId)
    {
        if (!manifest.TryGetProperty(PluginDeclarationSchema.Member, out var section))
            return new PluginDeclarationReading(null, null);

        if (!native)
            return new PluginDeclarationReading(null, WasmProblem);

        var reading = PluginDeclarations.Read(section);
        if (reading.Declaration?.Factory is not { } factory)
            return reading;

        var errors = PluginManifestValidator.ValidateDeclared(pluginTypeId, factory);
        return errors.Count == 0 ? reading : new PluginDeclarationReading(null, errors[0]);
    }
}
