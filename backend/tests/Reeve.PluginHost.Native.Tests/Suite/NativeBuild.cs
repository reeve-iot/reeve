using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

[assembly: AssemblyFixture(typeof(NativeBuild))]

namespace Reeve.PluginHost.Native.Tests.Suite;

public sealed class NativeBuild : IAsyncLifetime
{
    public const string UsuallyLeftOut = "health.get";
    public const string PluginName = "native-plugin";

    private const string LibraryVariable = "REEVE_LIBRARY_DIR";

    private static readonly string Backend = typeof(NativeBuild).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(metadata => metadata.Key == "BackendDirectory").Value!;

    private static readonly string Output = Path.Combine(AppContext.BaseDirectory, "native");
    private static readonly string HostDirectory = Path.Combine(Output, "host");
    private static readonly string PluginOutput = Path.Combine(Output, "plugin");

    private readonly SemaphoreSlim writesAndStarts = new(1);
    private readonly BuildSource source = new();
    private DirectoryInfo? directory;
    private PoolPluginFiles? files;
    private string? digest;

    public static string TwinPath { get; } = Path.Combine(
        Backend, "tests", "Fixtures", "NativePluginTwin", "bin", TestBuildOutput.Configuration, TestBuildOutput.FixtureTargetFramework, "NativePluginTwin.dll");

    internal NativePluginSettings Settings { get; } = NativePluginSettings.Default with { Directory = HostDirectory };

    internal PoolPluginFiles Files => files!;

    internal string Homes { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Native plugins run on Linux.");
        Directory.CreateDirectory(HostDirectory);
        await BuildAsync(await LibraryAsync());
        directory = Directory.CreateTempSubdirectory("native-");
        var fetched = PoolFileDirectory.Resolve("suite", directory.FullName);
        fetched.Prepare();
        Homes = fetched.PluginHomes;
        files = new PoolPluginFiles(fetched, source, TimeProvider.System, NullLogger.Instance);
        digest = await OfferAsync(null);
    }

    public async ValueTask DisposeAsync()
    {
        if (files is not null)
        {
            await files.DisposeAsync();
            Directory.Delete(Homes, recursive: true);
        }

        directory?.Delete(recursive: true);
        writesAndStarts.Dispose();
    }

    internal async Task<string> OfferAsync(PluginTypeDescriptor? declared, string leftOut = UsuallyLeftOut)
    {
        if (declared is null && leftOut == UsuallyLeftOut && digest is not null)
        {
            return digest;
        }

        declared ??= TwinSide.Description;
        var build = directory!.CreateSubdirectory("build-" + Guid.NewGuid().ToString("N")).FullName;
        File.Copy(Path.Combine(PluginOutput, "release", PluginName), Path.Combine(build, PluginName));
        new NativePluginFile(declared.PluginTypeId, "7.8.9", PluginName, PluginDeclarations.Of(declared)).WriteTo(build);
        await File.WriteAllTextAsync(Path.Combine(build, "left-out"), leftOut);
        var offered = source.Offer(build);
        await AloneAsync(async () => await files!.EnsureAsync(Side.PluginTypeId, offered, CancellationToken.None));
        return offered;
    }

    internal async Task<T> AloneAsync<T>(Func<Task<T>> writeOrStart)
    {
        await writesAndStarts.WaitAsync();
        try
        {
            return await writeOrStart();
        }
        finally
        {
            writesAndStarts.Release();
        }
    }

    private static async Task<string> LibraryAsync()
    {
        if (Environment.GetEnvironmentVariable(LibraryVariable) is { Length: > 0 } built)
        {
            return built;
        }

        var library = Path.Combine(Output, "library");
        await RunAsync(
            "dotnet", "the .NET SDK, clang and the headers of zlib", Path.Combine(Backend, "src", "Reeve.PluginHost.Native"), null,
            "publish", "-c", "Release", "-r", RuntimeInformation.RuntimeIdentifier, "-o", library, "-nodeReuse:false");
        return library;
    }

    private static async Task BuildAsync(string library)
    {
        File.Copy(Path.Combine(library, "libreeve.so"), Path.Combine(HostDirectory, "libreeve.so.1"), overwrite: true);
        await RunAsync("sh", "a C compiler and the static C library", Path.Combine(Backend, "native", "launch"), null, "build.sh", Path.Combine(HostDirectory, "reeve-launch"));
        await RunAsync("cargo", "Rust", Path.Combine(Backend, "tests", "Fixtures", PluginName), library, "build", "--release", "--locked", "--target-dir", PluginOutput);
    }

    private static async Task RunAsync(string program, string needs, string directory, string? library, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment[LibraryVariable] = library;
        foreach (var inherited in start.Environment.Keys.Where(name => name.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(inherited);
        }

        var step = $"The native behaviour suite needs {needs}: '{program} {arguments[0]}' in {directory}";
        try
        {
            using var process = Process.Start(start)!;
            var texts = await Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"{step} failed:\n{string.Concat(texts)}");
            }
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException($"{step} could not be started: {exception.Message}", exception);
        }
    }
}
