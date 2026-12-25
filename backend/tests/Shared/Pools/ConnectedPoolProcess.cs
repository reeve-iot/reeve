using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Reeve.Tests.Shared;

internal sealed class ConnectedPoolProcess : IAsyncDisposable
{
    public const string PoolIdVariable = "REEVE_POOL_ID";
    public const string UrlVariable = "REEVE_POOL_URL";
    public const string TokenVariable = "REEVE_POOL_TOKEN";
    public const string FilesDirectoryVariable = "REEVE_POOL_FILES_DIR";
    public const string SiloPortVariable = "REEVE_POOL_SILO_PORT";
    public const string GatewayPortVariable = "REEVE_POOL_GATEWAY_PORT";
    public const string HealthPortVariable = "REEVE_POOL_HEALTH_PORT";
    public const string AdvertisedAddressVariable = "REEVE_POOL_ADVERTISED_ADDRESS";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly Process process;
    private readonly string poolId;
    private readonly string filesRoot;
    private int disposed;
    private readonly object gate = new();
    private readonly StringBuilder error = new();
    private readonly List<(string Fragment, int Count, TaskCompletionSource Seen)> waiters = [];
    private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ConnectedPoolProcess(Process process, string poolId, string? filesBase, string filesRoot)
    {
        this.process = process;
        this.poolId = poolId;
        this.filesRoot = filesRoot;
        FilesBase = filesBase;
    }

    public string? FilesBase { get; }

    public string FilesDirectory
    {
        get
        {
            var folders = Directory.GetDirectories(filesRoot);
            return folders.Length == 1
                ? Path.Combine(folders[0], poolId)
                : throw new InvalidOperationException($"The pool has not prepared its files directory under '{filesRoot}' ({folders.Length} folders).");
        }
    }

    private static (int First, int Second, int Third) FreePorts()
    {
        using var first = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        using var second = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        using var third = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        third.Start();
        return (
            ((System.Net.IPEndPoint)first.LocalEndpoint).Port,
            ((System.Net.IPEndPoint)second.LocalEndpoint).Port,
            ((System.Net.IPEndPoint)third.LocalEndpoint).Port);
    }

    public static IReadOnlyList<string> BuildsIn(string poolFiles) =>
        Directory.Exists(poolFiles)
            ? Directory.GetDirectories(poolFiles).Where(directory => !directory.EndsWith(".partial", StringComparison.Ordinal)).ToList()
            : [];

    public int ProcessId { get; private set; }

    public bool HasExited => process.HasExited;

    public bool ExitObserved => exited.Task.IsCompleted;

    public string ExitState =>
        Volatile.Read(ref disposed) == 1 ? "disposed"
        : process.HasExited ? $"exited with code {process.ExitCode}"
        : "still running";

    public async Task WaitForErrorAsync(string fragment, int count = 1, TimeSpan? bound = null)
    {
        var limit = bound ?? HangGuard;
        TaskCompletionSource seen;
        lock (gate)
        {
            if (Occurrences(error.ToString(), fragment) >= count)
            {
                return;
            }

            seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((fragment, count, seen));
        }

        try
        {
            await seen.Task.WaitAsync(limit);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The pool process did not write '{fragment}' {count} time(s) to its error output within {limit.TotalSeconds:0} s.");
        }
    }

    public string ErrorText
    {
        get
        {
            lock (gate)
            {
                return error.ToString();
            }
        }
    }

    public static ConnectedPoolProcess Start(IReadOnlyDictionary<string, string> variables, bool addFilesDirectory = true, IReadOnlyList<string>? arguments = null)
    {
        var startInfo = new ProcessStartInfo(DotnetPath())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"));
        foreach (var argument in arguments ?? [])
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment.Clear();
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            if (name is "PATH" or "HOME" or "DOTNET_ROOT" || name.StartsWith("DOTNET_", StringComparison.Ordinal))
            {
                startInfo.Environment[name] = (string?)entry.Value ?? string.Empty;
            }
        }

        foreach (var variable in variables)
        {
            startInfo.Environment[variable.Key] = variable.Value;
        }

        var (siloPort, gatewayPort, healthPort) = FreePorts();
        if (!variables.ContainsKey(SiloPortVariable))
        {
            startInfo.Environment[SiloPortVariable] = siloPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (!variables.ContainsKey(GatewayPortVariable))
        {
            startInfo.Environment[GatewayPortVariable] = gatewayPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (!variables.ContainsKey(HealthPortVariable))
        {
            startInfo.Environment[HealthPortVariable] = healthPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (!variables.ContainsKey(AdvertisedAddressVariable))
        {
            startInfo.Environment[AdvertisedAddressVariable] = "127.0.0.1";
        }

        string? filesBase = null;
        if (addFilesDirectory && !variables.ContainsKey(FilesDirectoryVariable))
        {
            filesBase = Path.Combine(Path.GetTempPath(), "pool-files-" + Guid.NewGuid().ToString("N"));
            startInfo.Environment[FilesDirectoryVariable] = filesBase;
        }

        var started = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var result = new ConnectedPoolProcess(started, variables.GetValueOrDefault(PoolIdVariable, ""), filesBase, startInfo.Environment.TryGetValue(FilesDirectoryVariable, out var filesDirectory) && filesDirectory is not null ? Path.GetFullPath(filesDirectory) : string.Empty);
        started.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                lock (result.gate)
                {
                    result.error.AppendLine(args.Data);
                    var text = result.error.ToString();
                    foreach (var waiter in result.waiters.Where(waiter => Occurrences(text, waiter.Fragment) >= waiter.Count).ToArray())
                    {
                        result.waiters.Remove(waiter);
                        waiter.Seen.TrySetResult();
                    }
                }
            }
        };
        started.OutputDataReceived += (_, _) => { };
        started.Exited += (_, _) => result.exited.TrySetResult();
        started.Start();
        result.ProcessId = started.Id;
        started.BeginErrorReadLine();
        started.BeginOutputReadLine();
        return result;
    }

    public Task<int> StopAsync()
    {
        process.SafeHandle.Signal(PosixSignal.SIGTERM);
        return ExitCodeAsync();
    }

    public async Task<int> ExitCodeAsync()
    {
        await exited.Task.WaitAsync(HangGuard);
        process.WaitForExit();
        return process.ExitCode;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await exited.Task.WaitAsync(HangGuard);
        }

        process.Dispose();
        if (FilesBase is not null && Directory.Exists(FilesBase))
        {
            Directory.Delete(FilesBase, recursive: true);
        }
    }

    private static int Occurrences(string text, string fragment)
    {
        var count = 0;
        for (var index = text.IndexOf(fragment, StringComparison.Ordinal); index >= 0; index = text.IndexOf(fragment, index + fragment.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string DotnetPath()
    {
        var current = Environment.ProcessPath;
        return current is not null && string.Equals(Path.GetFileNameWithoutExtension(current), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? current
            : "dotnet";
    }
}
