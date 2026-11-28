using System.Reflection;

namespace Reeve.PluginDev;

internal static class EmbeddedSchema
{
    private const string ResourceName = "Reeve.PluginDev.deployment.schema.json";

    internal static string Read()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded schema resource '{ResourceName}' is missing from the tool assembly. "
                + $"Available: {string.Join(", ", assembly.GetManifestResourceNames())}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
