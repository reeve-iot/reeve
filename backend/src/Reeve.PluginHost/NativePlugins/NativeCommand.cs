using System.Diagnostics;
using System.Globalization;

namespace Reeve.PluginHost.NativePlugins;

internal sealed record NativeCommand(
    string Launcher,
    string PrivateDirectory,
    string BuildDirectory,
    string LibraryDirectory,
    long MemoryLimitBytes,
    IReadOnlyDictionary<string, string> Environment,
    string Program,
    IReadOnlyList<string> Arguments)
{
    public ProcessStartInfo ToStart() => new(Launcher,
    [
        PrivateDirectory,
        BuildDirectory,
        LibraryDirectory,
        MemoryLimitBytes.ToString(CultureInfo.InvariantCulture),
        .. Environment.Select(static variable => $"{variable.Key}={variable.Value}"),
        "--",
        Program,
        .. Arguments,
    ])
    {
        WorkingDirectory = PrivateDirectory,
        StandardInputHandle = File.OpenNullHandle(),
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
}
