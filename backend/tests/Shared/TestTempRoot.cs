using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Reeve.Tests.Shared;

internal static class TestTempRoot
{
    private const string RunsDirectoryNamePrefix = "reeve-test-runs";
    private const string LockSuffix = ".lock";
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    private static string? _runDirectory;
    private static string? _lockPath;
    private static FileStream? _lock;

    [ModuleInitializer]
    internal static void Initialize()
    {
        if (Interlocked.Exchange(ref _runDirectory, "") is not null)
            return;

        try
        {
            var baseTemp = Path.GetTempPath();

            if (baseTemp.Contains(RunsDirectoryNamePrefix, StringComparison.Ordinal))
                return;

            var runsDirectory = CreateRunsDirectory(baseTemp);
            SweepDeadRuns(runsDirectory, Grace);

            var name = $"{Environment.ProcessId}-{Guid.NewGuid():N}"[..24];
            var lockPath = Path.Combine(runsDirectory, name + LockSuffix);
            var runDirectory = Path.Combine(runsDirectory, name);

            _lock = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            _lockPath = lockPath;
            Directory.CreateDirectory(runDirectory);
            _runDirectory = runDirectory;

            SetTempEnvironment(runDirectory);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Teardown();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"TestTempRoot: private temp root disabled, tests use the shared temp: {ex.Message}");
        }
    }

    private static string CreateRunsDirectory(string baseTemp)
    {
        var path = Path.Combine(baseTemp, $"{RunsDirectoryNamePrefix}-{Environment.UserName}");
        if (OperatingSystem.IsWindows())
            return Directory.CreateDirectory(path).FullName;

        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var info = Directory.CreateDirectory(path, OwnerOnly);
        if (info.LinkTarget is not null)
            throw new IOException($"{path} is a symbolic link");

        File.SetUnixFileMode(path, OwnerOnly);
        return path;
    }

    private static void SetTempEnvironment(string directory)
    {
        Environment.SetEnvironmentVariable("TMPDIR", directory);
        SetNativeEnvironment("TMPDIR", directory);
        if (OperatingSystem.IsWindows())
        {
            Environment.SetEnvironmentVariable("TEMP", directory);
            Environment.SetEnvironmentVariable("TMP", directory);
        }

        Environment.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1");
        Environment.SetEnvironmentVariable("UseSharedCompilation", "false");
        Environment.SetEnvironmentVariable("DOTNET_CLI_USE_MSBUILD_SERVER", "0");
    }

    private static void SetNativeEnvironment(string name, string value)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            NativeSetEnv(name, value, 1);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            try { MuslSetEnv(name, value, 1); }
            catch (Exception) { }
        }
    }

    [DllImport("libc.so.6", EntryPoint = "setenv")]
    private static extern int NativeSetEnv(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value,
        int overwrite);

    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int MuslSetEnv(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value,
        int overwrite);

    private static void Teardown()
    {
        var directory = _runDirectory;
        if (string.IsNullOrEmpty(directory))
            return;

        var removed = TryDelete(directory);
        try
        {
            _lock?.Dispose();
            if (removed && _lockPath is not null)
                File.Delete(_lockPath);
        }
        catch (Exception)
        {
        }
    }

    internal static void SweepDeadRuns(string runsDirectory, TimeSpan grace)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(runsDirectory).ToList())
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(entry) < grace)
                    continue;

                if (entry.EndsWith(LockSuffix, StringComparison.Ordinal))
                    SweepLocked(runsDirectory, entry);
                else if (Directory.Exists(entry) && !File.Exists(entry + LockSuffix))
                    TryDelete(entry);
            }
            catch (Exception)
            {
            }
        }
    }

    private static void SweepLocked(string runsDirectory, string lockPath)
    {
        var name = Path.GetFileNameWithoutExtension(lockPath);
        if (OwnerProcessExists(name))
            return;

        using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (TryDelete(Path.Combine(runsDirectory, name)))
        {
            probe.Dispose();
            File.Delete(lockPath);
        }
    }

    private static bool OwnerProcessExists(string runName)
    {
        var dash = runName.IndexOf('-');
        if (dash <= 0 || !int.TryParse(runName.AsSpan(0, dash), out var pid))
            return true;

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryDelete(string directory)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!Directory.Exists(directory))
                    return true;
                Directory.Delete(directory, recursive: true);
                return true;
            }
            catch (Exception)
            {
                MakeWritable(directory);
            }
        }

        return !Directory.Exists(directory);
    }

    private static void MakeWritable(string directory)
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
                File.SetAttributes(entry, FileAttributes.Normal);
        }
        catch (Exception)
        {
        }
    }
}
