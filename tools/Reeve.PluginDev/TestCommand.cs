using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Reeve.PluginDev;

internal static class TestCommand
{
    public static async Task<int> RunAsync(string[] args, ILogger log)
    {
        var parsed = CommandLineArgs.Parse(args);
        var projectPath = Path.GetFullPath(parsed.Require("project"));
        var testsPath = Path.Combine(projectPath, "tests");
        if (!Directory.Exists(testsPath))
        {
            log.LogError("Tests folder not found: {Path}. Expected sibling 'tests/' next to the plugin csproj.", testsPath);
            return 2;
        }

        log.LogInformation("Running dotnet test in {Path}.", testsPath);
        var psi = new ProcessStartInfo("dotnet", $"test \"{testsPath}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start dotnet test.");
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.WriteLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync();
        return proc.ExitCode;
    }
}
