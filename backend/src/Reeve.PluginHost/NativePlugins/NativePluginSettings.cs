using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Reeve.PluginHost.Python;

namespace Reeve.PluginHost.NativePlugins;

internal sealed record NativePluginSettings(string Directory, long MemoryLimitBytes)
{
    public const string MemoryLimitVariable = "REEVE_POOL_NATIVE_MEMORY_LIMIT_MB";

    private const int DefaultMemoryLimit = 512;

    public static NativePluginSettings Default { get; } = Of(DefaultMemoryLimit);

    public string PoolId { get; init; } = "";

    public PythonRuntime? Python { get; init; }

    public string Launcher => Path.Combine(Directory, "reeve-launch");

    public static bool TryRead(Func<string, string?> lookup, [NotNullWhen(true)] out NativePluginSettings? settings, [NotNullWhen(false)] out string? error)
    {
        settings = Default;
        error = null;
        if (lookup(MemoryLimitVariable) is not { } text)
        {
            return true;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var megabytes))
        {
            settings = null;
            error = $"{MemoryLimitVariable} must be a whole number of MiB, the memory one native plugin may use, or 0 for no limit.";
            return false;
        }

        settings = Of(megabytes);
        return true;
    }

    private static NativePluginSettings Of(int megabytes) => new(Path.Combine(AppContext.BaseDirectory, "native"), (long)megabytes << 20);
}
