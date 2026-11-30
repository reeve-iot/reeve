using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class UnrecordedPluginTypesTests : IDisposable
{
    private const string Type = "acme-agent";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "unrecorded-" + Guid.NewGuid().ToString("N"));
    private readonly LevelLog<UnrecordedPluginTypesTests> _log = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private IReadOnlyList<InstalledPluginManifest> Install(string repositoryDirectory)
    {
        var dir = Path.Combine(_root, repositoryDirectory, "1.0.0");
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{Type}}","dllAssetName":"Reeve.Plugins.Acme.dll","version":"1.0.0"}""");
        return InstalledPluginManifest.ScanInstallRoot(_root, _ => { }).ToList();
    }

    [Fact]
    public void A_directory_with_no_record_is_removed()
    {
        var manifests = Install(Guid.NewGuid().ToString("D"));

        var removed = UnrecordedPluginTypes.Remove(Type, manifests, _root, _log);

        removed.Should().Be(1);
        Directory.Exists(manifests[0].DirectoryPath).Should().BeFalse();
    }

    [Fact]
    public void A_directory_that_is_not_at_root_repository_version_stays_with_a_warning()
    {
        var manifests = Install("not-a-repository");

        var removed = UnrecordedPluginTypes.Remove(Type, manifests, _root, _log);

        removed.Should().Be(0);
        Directory.Exists(manifests[0].DirectoryPath).Should().BeTrue();
        _log.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }
}
