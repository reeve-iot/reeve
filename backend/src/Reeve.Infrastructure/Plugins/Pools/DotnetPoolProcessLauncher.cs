using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;

namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed class DotnetPoolProcessLauncher : IPoolProcessLauncher
{
    private const string HostPathVariable = "DOTNET_HOST_PATH";
    private const string DefaultHost = "dotnet";

    public IPoolProcess Launch(PoolLaunchRequest request, Action<string> onOutputLine)
    {
        var toPool = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var fromPool = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        Process? process = null;
        try
        {
            var startInfo = new ProcessStartInfo(ResolveHost())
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
            startInfo.ArgumentList.Add(toPool.GetClientHandleAsString());
            startInfo.ArgumentList.Add("--out");
            startInfo.ArgumentList.Add(fromPool.GetClientHandleAsString());
            startInfo.Environment.Clear();
            foreach (var variable in PoolChildEnvironment.Select(CurrentEnvironment()))
            {
                startInfo.Environment[variable.Key] = variable.Value;
            }

            process = Process.Start(startInfo) ?? throw new InvalidOperationException("The pool process did not start.");
            toPool.DisposeLocalCopyOfClientHandle();
            fromPool.DisposeLocalCopyOfClientHandle();
            return new DotnetPoolProcess(process, toPool, fromPool, onOutputLine);
        }
        catch
        {
            process?.Dispose();
            toPool.Dispose();
            fromPool.Dispose();
            throw;
        }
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

    private sealed class DotnetPoolProcess : IPoolProcess
    {
        private readonly Process process;
        private readonly AnonymousPipeServerStream toPool;
        private readonly AnonymousPipeServerStream fromPool;
        private readonly PoolOutputPump standardOutput;
        private readonly PoolOutputPump standardError;
        private int disposed;

        internal DotnetPoolProcess(Process process, AnonymousPipeServerStream toPool, AnonymousPipeServerStream fromPool, Action<string> onOutputLine)
        {
            this.process = process;
            this.toPool = toPool;
            this.fromPool = fromPool;
            ProcessId = process.Id;
            standardOutput = new PoolOutputPump(process.StandardOutput, onOutputLine);
            standardError = new PoolOutputPump(process.StandardError, onOutputLine);
            Exited = WaitForExitAsync();
        }

        public int ProcessId { get; }

        public Stream FromPool => fromPool;

        public Stream ToPool => toPool;

        public Task<int> Exited { get; }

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

            if (!Exited.IsCompleted)
            {
                Kill();
            }

            await toPool.DisposeAsync().ConfigureAwait(false);
            await fromPool.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(Exited, standardOutput.Completed, standardError.Completed).ConfigureAwait(false);
            process.Dispose();
        }

        private async Task<int> WaitForExitAsync()
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
    }
}
