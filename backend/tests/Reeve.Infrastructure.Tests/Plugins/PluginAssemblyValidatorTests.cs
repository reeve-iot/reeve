using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginAssemblyValidatorTests : IDisposable
{
    private readonly string _tempFile = Path.GetTempFileName();

    public void Dispose()
    {
        try { File.Delete(_tempFile); } catch { }
    }

    [Fact]
    public void IsManagedAssembly_accepts_a_real_managed_assembly()
    {
        var path = typeof(PluginAssemblyValidator).Assembly.Location;

        var ok = PluginAssemblyValidator.IsManagedAssembly(path, out var reason);

        ok.Should().BeTrue();
        reason.Should().BeNull();
    }

    [Fact]
    public void IsManagedAssembly_rejects_arbitrary_bytes_renamed_to_dll()
    {
        File.WriteAllText(_tempFile, "#!/bin/sh\necho this is not a dll\n");

        var ok = PluginAssemblyValidator.IsManagedAssembly(_tempFile, out var reason);

        ok.Should().BeFalse();
        reason.Should().Be("not_pe_image");
    }

    [Fact]
    public void IsManagedAssembly_rejects_an_empty_file()
    {
        File.WriteAllBytes(_tempFile, []);

        var ok = PluginAssemblyValidator.IsManagedAssembly(_tempFile, out var reason);

        ok.Should().BeFalse();
        reason.Should().Be("not_pe_image");
    }

    [Fact]
    public void IsManagedAssembly_rejects_a_directory_path_as_unreadable()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PluginAssemblyValidatorTests_dir_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ok = PluginAssemblyValidator.IsManagedAssembly(dir, out var reason);

            ok.Should().BeFalse();
            reason.Should().StartWith("unreadable:");
        }
        finally
        {
            try { Directory.Delete(dir); } catch { }
        }
    }
}
