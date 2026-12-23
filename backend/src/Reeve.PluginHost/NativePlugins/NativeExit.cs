using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Reeve.PluginHost.NativePlugins;

internal sealed record NativeExit(string Text)
{
    public static NativeExit Of(ProcessExitStatus status, IReadOnlyList<string> lastErrors)
    {
        var end = status.Signal is { } signal
            ? $"The plugin's process was ended by the signal {NameOf(signal)}."
            : $"The plugin's process ended with exit code {status.ExitCode.ToString(CultureInfo.InvariantCulture)}.";
        return new NativeExit(lastErrors.Count == 0 ? end : $"{end} Its last errors:\n{string.Join('\n', lastErrors)}");
    }

    private static string NameOf(PosixSignal signal) => (int)signal switch
    {
        4 => "SIGILL",
        6 => "SIGABRT",
        7 => "SIGBUS",
        8 => "SIGFPE",
        11 => "SIGSEGV",
        _ => signal.ToString(),
    };
}
