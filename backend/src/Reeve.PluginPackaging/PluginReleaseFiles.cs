namespace Reeve.PluginPackaging;

public static class PluginReleaseFiles
{
    public static bool IsDebugSymbols(string path) => path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase);
}
