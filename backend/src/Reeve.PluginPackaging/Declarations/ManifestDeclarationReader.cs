using System.Text.Json;

namespace Reeve.PluginPackaging.Declarations;

public static class ManifestDeclarationReader
{
    private const string WasmProblem = "A WASM plugin declares nothing in its manifest.";

    public static PluginDeclarationReading Read(
        JsonElement manifest,
        bool native,
        string pluginTypeId,
        Func<string, PluginFactoryDescriptor, IReadOnlyList<string>> validateFactory)
    {
        if (!manifest.TryGetProperty(PluginDeclarationSchema.Member, out var section))
            return new PluginDeclarationReading(null, null);

        if (!native)
            return new PluginDeclarationReading(null, WasmProblem);

        var reading = PluginDeclarations.Read(section);
        if (reading.Declaration?.Factory is not { } factory)
            return reading;

        var errors = validateFactory(pluginTypeId, factory);
        return errors.Count == 0 ? reading : new PluginDeclarationReading(null, errors[0]);
    }
}
