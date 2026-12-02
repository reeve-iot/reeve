using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed class DotnetPoolProcessLauncher : IPoolProcessLauncher
{
    private const string HostPathVariable = "DOTNET_HOST_PATH";
    private const string DefaultHost = "dotnet";

    private static readonly TimeSpan OutputDrainBudget = TimeSpan.FromSeconds(2);
    private static readonly Lock LaunchGate = new();

    private readonly string? hostExecutable;

    public DotnetPoolProcessLauncher()
        : this(null)
    {
    }

    internal DotnetPoolProcessLauncher(string? hostExecutable)
    {
        this.hostExecutable = hostExecutable;
    }

    public IPoolProcess Launch(PoolLaunchRequest request, Action<string> onOutputLine)
    {
        var (process, toPool, fromPool) = Start(request, hostExecutable);
        return new DotnetPoolProcess(process, toPool, fromPool, onOutputLine);
    }

    private static (Process Process, AnonymousPipeServerStream ToPool, AnonymousPipeServerStream FromPool) Start(PoolLaunchRequest request, string? hostExecutable)
    {
        lock (LaunchGate)
        {
            var toPool = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            var fromPool = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            try
            {
                var startInfo = CreateStartInfo(request, toPool.GetClientHandleAsString(), fromPool.GetClientHandleAsString(), CurrentEnvironment(), hostExecutable);
                var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The pool process did not start.");
                toPool.DisposeLocalCopyOfClientHandle();
                fromPool.DisposeLocalCopyOfClientHandle();
                return (process, toPool, fromPool);
            }
            catch
            {
                toPool.Dispose();
                fromPool.Dispose();
                throw;
            }
        }
    }

    internal static ProcessStartInfo CreateStartInfo(
        PoolLaunchRequest request, string inHandle, string outHandle, IEnumerable<KeyValuePair<string, string>> parentEnvironment,
        string? hostExecutable = null)
    {
        var startInfo = new ProcessStartInfo(hostExecutable ?? ResolveHost())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(request.HostAssemblyPath))!,
        };
        startInfo.ArgumentList.Add(request.HostAssemblyPath);
        startInfo.ArgumentList.Add("--pool");
        startInfo.ArgumentList.Add(request.PoolId);
        startInfo.ArgumentList.Add("--replica");
        startInfo.ArgumentList.Add(request.ReplicaId.Value.ToString("D", CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--in");
        startInfo.ArgumentList.Add(inHandle);
        startInfo.ArgumentList.Add("--out");
        startInfo.ArgumentList.Add(outHandle);
        startInfo.Environment.Clear();
        foreach (var variable in PoolChildEnvironment.Select(parentEnvironment))
        {
            startInfo.Environment[variable.Key] = variable.Value;
        }

        return startInfo;
    }

    private static string ResolveHost()
    {
        var configured = Environment.GetEnvironmentVariable(HostPathVariable);
        if (!string.IsNullOrEmpty(configured))
        {
            return configured;
        }

        var current = Environment.ProcessPath;
        return current is not null && string.Equals(Path.GetFileNameWithoutExtension(current), DefaultHost, StringComparison.OrdinalIgnoreCase)
            ? current
            : DefaultHost;
    }

    private static IEnumerable<KeyValuePair<string, string>> CurrentEnvironment() =>
        Environment.GetEnvironmentVariables()
            .Cast<DictionaryEntry>()
            .Select(entry => new KeyValuePair<string, string>((string)entry.Key, (string?)entry.Value ?? string.Empty));

    internal sealed class DotnetPoolProcess : IPoolProcess
    {
        private readonly Process process;
        private readonly AnonymousPipeServerStream toPool;
        private readonly AnonymousPipeServerStream fromPool;
        private readonly PoolOutputTail tail = new();
        private readonly PoolOutputPump standardOutput;
        private readonly PoolOutputPump standardError;
        private int disposed;

        internal DotnetPoolProcess(Process process, AnonymousPipeServerStream toPool, AnonymousPipeServerStream fromPool, Action<string> onOutputLine)
        {
            this.process = process;
            this.toPool = toPool;
            this.fromPool = fromPool;
            ProcessId = process.Id;
            standardOutput = new PoolOutputPump(process.StandardOutput, onOutputLine, tail);
            standardError = new PoolOutputPump(process.StandardError, onOutputLine, tail);
            Exited = WaitForExitAsync();
        }

        public int ProcessId { get; }

        public Stream FromPool => fromPool;

        public Stream ToPool => toPool;

        public Task<int> Exited { get; }

        public Task OutputEnded => Task.WhenAll(standardOutput.Completed, standardError.Completed);

        public IReadOnlyList<string> LastOutputLines => tail.Snapshot();

        public long DroppedOutputLines => standardOutput.DroppedLines + standardError.DroppedLines;

        public void Kill()
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            ExceptionDispatchInfo? killFailure = null;
            try
            {
                if (!Exited.IsCompleted)
                {
                    Kill();
                }
            }
            catch (Exception exception)
            {
                killFailure = ExceptionDispatchInfo.Capture(exception);
            }

            await toPool.DisposeAsync().ConfigureAwait(false);
            await fromPool.DisposeAsync().ConfigureAwait(false);
            if (killFailure is not null)
            {
                process.Dispose();
                killFailure.Throw();
            }

            await Exited.ConfigureAwait(false);
            try
            {
                await Task.WhenAll(standardOutput.Completed, standardError.Completed).WaitAsync(OutputDrainBudget).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
            process.Dispose();
        }

        private async Task<int> WaitForExitAsync()
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
    }
}
