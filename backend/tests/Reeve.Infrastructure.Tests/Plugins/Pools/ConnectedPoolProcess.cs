using System.Collections;
using System.Diagnostics;
using System.Text;
using Reeve.PluginHost;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class ConnectedPoolProcess : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly Process process;
    private readonly object gate = new();
    private readonly StringBuilder error = new();
    private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ConnectedPoolProcess(Process process)
    {
        this.process = process;
    }

    public int ProcessId => process.Id;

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

    public static ConnectedPoolProcess Start(IReadOnlyDictionary<string, string> variables)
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

        var started = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var result = new ConnectedPoolProcess(started);
        started.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                lock (result.gate)
                {
                    result.error.AppendLine(args.Data);
                }
            }
        };
        started.OutputDataReceived += (_, _) => { };
        started.Exited += (_, _) => result.exited.TrySetResult();
        started.Start();
        started.BeginErrorReadLine();
        started.BeginOutputReadLine();
        return result;
    }

    public async Task<int> ExitCodeAsync()
    {
        await exited.Task.WaitAsync(HangGuard);
        process.WaitForExit();
        return process.ExitCode;
    }

    public async ValueTask DisposeAsync()
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await exited.Task.WaitAsync(HangGuard);
        }

        process.Dispose();
    }

    private static string DotnetPath()
    {
        var current = Environment.ProcessPath;
        return current is not null && string.Equals(Path.GetFileNameWithoutExtension(current), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? current
            : "dotnet";
    }
}
