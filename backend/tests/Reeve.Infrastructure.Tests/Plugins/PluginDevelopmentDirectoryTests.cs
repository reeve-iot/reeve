using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDevelopmentDirectoryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("reeve-development-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void A_rebuilt_executable_is_offered_with_the_time_of_its_build()
    {
        var directory = Path.Combine(root, NativePackage.TypeId);
        var package = new NativePackage().Built();
        package.WriteTo(directory);
        File.WriteAllText(Path.Combine(directory, InstalledPluginManifest.FileName), package.Manifest());
        var rebuilt = DateTime.UtcNow.AddHours(1);
        File.SetLastWriteTimeUtc(Path.Combine(directory, NativePackage.X64, NativePackage.Executable), rebuilt);

        var build = new PluginDevelopmentDirectory(
            Options.Create(new PluginsOptions { PluginsDirectory = root }), NullLogger<PluginDevelopmentDirectory>.Instance).Read().Should().ContainSingle().Subject;

        build.Manifest.Executable.Should().Be(NativePackage.Executable);
        build.BuiltUtc.Should().BeCloseTo(rebuilt, TimeSpan.FromMilliseconds(1));
    }
}
