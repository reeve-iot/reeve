using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.Tests.Shared;
using Xunit;

[assembly: AssemblyFixture(typeof(NativeBuild))]

namespace Reeve.PluginHost.Native.Tests.Suite;

public sealed class NativeBuild : IAsyncLifetime
{
    public const string LibraryVariable = "REEVE_LIBRARY_DIR";
    public const string PluginName = "native-plugin";

    private static readonly string Backend = typeof(NativeBuild).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(metadata => metadata.Key == "BackendDirectory").Value!;

    private static readonly string Output = Path.Combine(AppContext.BaseDirectory, "native");

    public static string RunsDirectory { get; } = Path.Combine(Output, "runs");

    public static string TwinPath { get; } = Path.Combine(
        Backend, "tests", "Fixtures", "NativePluginTwin", "bin", TestBuildOutput.Configuration, TestBuildOutput.FixtureTargetFramework, "NativePluginTwin.dll");

    public string LibraryDirectory { get; private set; } = Path.Combine(Output, "library");

    public string LibraryPath => Path.Combine(LibraryDirectory, "libreeve.so");

    public string PluginPath { get; } = Path.Combine(Output, "plugin", "release", PluginName);

    public async ValueTask InitializeAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Native plugins run on Linux.");
        if (Environment.GetEnvironmentVariable(LibraryVariable) is { Length: > 0 } built)
        {
            LibraryDirectory = built;
        }
        else
        {
            var project = Path.Combine(Backend, "src", "Reeve.PluginHost.Native");
            await RunAsync("dotnet", project, "publish", "-c", "Release", "-r", RuntimeInformation.RuntimeIdentifier, "-o", LibraryDirectory, "-nodeReuse:false");
        }

        await RunAsync("sh", Path.Combine(Backend, "native", "launch"), "build.sh", Path.Combine(LibraryDirectory, "reeve-launch"));
        await RunAsync("cargo", Path.Combine(Backend, "tests", "Fixtures", PluginName), "build", "--release", "--locked", "--target-dir", Path.Combine(Output, "plugin"));
        File.Copy(LibraryPath, Path.Combine(LibraryDirectory, "libreeve.so.1"), overwrite: true);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task RunAsync(string program, string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment[LibraryVariable] = LibraryDirectory;
        foreach (var inherited in start.Environment.Keys.Where(name => name.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(inherited);
        }

        using var process = Process.Start(start)!;
        var texts = await Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{program} {arguments[0]} failed in {directory}:\n{string.Concat(texts)}");
        }
    }
}
