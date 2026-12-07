namespace Reeve.PluginPackaging;

public static class PluginWasmAbi
{
    public const string CurrentAbiVersion = "1.0.0";

    public const int CurrentAbiMajor = 1;

    public static bool IsSupportedAbiVersion(string? abiVersion)
    {
        if (string.IsNullOrWhiteSpace(abiVersion))
        {
            return false;
        }

        var trimmed = abiVersion.Trim();
        var dot = trimmed.IndexOf('.');
        var majorStr = dot < 0 ? trimmed : trimmed[..dot];
        if (!int.TryParse(majorStr, out var major) || major < 0)
        {
            return false;
        }

        return major == CurrentAbiMajor;
    }
}
