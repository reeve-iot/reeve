using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Reeve.PluginDev;

internal static class WatchCommand
{
    public static async Task<int> RunAsync(string[] args, ILogger log, ILoggerFactory loggerFactory)
    {
        var parsed = CommandLineArgs.Parse(args);
        var projectPath = Path.GetFullPath(parsed.Require("project"));
        var backendUrl = parsed.Require("backend").TrimEnd('/');
        var instance = parsed.Require("instance");
        var debounceMs = int.TryParse(parsed.GetValueOrDefault("debounce-ms"), out var d) ? d : 250;
        var authHeader = parsed.GetValueOrDefault("auth-header");

        if (!Directory.Exists(projectPath))
        {
            log.LogError("Project directory not found: {Path}", projectPath);
            return 2;
        }

        using var httpClient = new HttpClient();
        if (!string.IsNullOrEmpty(authHeader))
        {
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authHeader);
        }

        log.LogInformation("Watching {Path} (debounce {Debounce}ms). Reloading instance {Instance} at {Backend}.",
            projectPath, debounceMs, instance, backendUrl);

        using var watcher = new FileSystemWatcher(projectPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        watcher.Filters.Add("*.cs");
        watcher.Filters.Add("*.csproj");

        var debouncer = new Debouncer(TimeSpan.FromMilliseconds(debounceMs));
        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        FileSystemEventHandler onChange = (_, e) =>
        {
            if (e.FullPath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || e.FullPath.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                return;
            }
            debouncer.Bump(() =>
            {
                _ = RebuildAndReloadAsync(projectPath, backendUrl, instance, httpClient, log, cts.Token);
            });
        };
        watcher.Changed += onChange;
        watcher.Created += onChange;
        watcher.Deleted += onChange;
        watcher.Renamed += (s, e) => onChange(s, new FileSystemEventArgs(WatcherChangeTypes.Renamed, Path.GetDirectoryName(e.FullPath) ?? "", e.Name ?? ""));

        log.LogInformation("Press Ctrl+C to stop.");
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        return 0;
    }

    private static async Task RebuildAndReloadAsync(
        string projectPath,
        string backendUrl,
        string instance,
        HttpClient httpClient,
        ILogger log,
        CancellationToken ct)
    {
        log.LogInformation("Rebuilding...");
        var buildCode = await RunProcessAsync("dotnet", $"build \"{projectPath}\"", log, ct);
        if (buildCode != 0)
        {
            log.LogWarning("Build failed (exit {Code}); skipping reload.", buildCode);
            return;
        }

        log.LogInformation("Build OK; requesting reload via the plugin reload endpoint.");
        var url = $"{backendUrl}/api/plugins/instances/{instance}/reload";
        try
        {
            using var response = await httpClient.PostAsync(url, content: null, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                log.LogInformation("Reload OK: {Status} {Body}", (int)response.StatusCode, body);
            }
            else
            {
                log.LogWarning("Reload returned {Status}: {Body}", (int)response.StatusCode, body);
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Reload request failed.");
        }
    }

    private static async Task<int> RunProcessAsync(string filename, string args, ILogger log, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(filename, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process: {filename} {args}");
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.WriteLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(ct);
        return proc.ExitCode;
    }

    private sealed class Debouncer
    {
        private readonly TimeSpan delay;
        private readonly object gate = new();
        private CancellationTokenSource? pending;

        public Debouncer(TimeSpan delay) { this.delay = delay; }

        public void Bump(Action action)
        {
            lock (gate)
            {
                pending?.Cancel();
                pending?.Dispose();
                pending = new CancellationTokenSource();
                var token = pending.Token;
                _ = Task.Run(async () =>
                {
                    try { await Task.Delay(delay, token); }
                    catch (TaskCanceledException) { return; }
                    action();
                });
            }
        }
    }
}
