namespace Reeve.PluginPackaging.Loading;

public static class HostSharedAssemblies
{
    private const string ResourceName = "Reeve.PluginPackaging.HostSharedAssemblies.txt";

    public static IReadOnlyList<string> Names { get; } = Read();

    public static bool IsShared(string? assemblyName) =>
        Names.Any(shared => string.Equals(shared, assemblyName, StringComparison.OrdinalIgnoreCase));

    private static string[] Read()
    {
        using var stream = typeof(HostSharedAssemblies).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The host-shared assembly list is not embedded in Reeve.PluginPackaging.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith('#'))
            .ToArray();
    }
}
