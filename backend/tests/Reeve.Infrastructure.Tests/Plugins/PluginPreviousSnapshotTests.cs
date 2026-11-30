using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginPreviousSnapshotTests : IDisposable
{
    private const string Entry = "Reeve.Plugins.Fixture.dll";
    private const string TypeId = "fixture.plugin";
    private readonly string _repoRoot = Path.Combine(Path.GetTempPath(), "reeve-prev-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_repoRoot, recursive: true); } catch (IOException) { }
    }

    private static string Flat(string version, char hash) =>
        $"{{\"pluginTypeId\":\"{TypeId}\",\"version\":\"{version}\",\"displayName\":\"P\",\"dllAssetName\":\"{Entry}\",\"sha256\":\"{new string(hash, 64)}\"}}";

    private static string List(string version) =>
        $"{{\"pluginTypeId\":\"{TypeId}\",\"version\":\"{version}\",\"displayName\":\"P\",\"dllAssetName\":\"{Entry}\",\"builds\":[{{\"targetFramework\":\"net10.0\",\"sha256\":\"{new string('c', 64)}\"}}]}}";

    private void OnDisk(string version, string manifest)
    {
        var dir = Path.Combine(_repoRoot, version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), manifest);
    }

    private static PluginInstallation Installed(string version, string? artifactDigest = null)
    {
        var installation = new PluginInstallation(Guid.NewGuid(), TypeId, version, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetArtifactSnapshot(artifactDigest, null);
        return installation;
    }

    private Task<PluginSnapshot?> Previous(string candidateVersion, params PluginInstallation[] installations) =>
        PluginRepositoryService.PreviousSnapshotAsync(_repoRoot, TypeId, candidateVersion, installations, NullLogger.Instance, CancellationToken.None);

    private static PluginSnapshot Candidate(string manifestJson, string layerDigest)
    {
        var manifest = PluginRepositoryService.ParseManifest(manifestJson);
        return new PluginSnapshot(TypeId, Entry, null, SignatureStatus.Unsigned, null, manifest.Capabilities, manifest.Version,
            PluginRepositoryService.AnomalyDigest(manifest, layerDigest), manifest.Loader);
    }

    [Fact]
    public async Task A_flat_reinstall_of_the_installed_version_with_different_code_raises_the_same_version_anomaly()
    {
        OnDisk("1.0.0", Flat("1.0.0", 'a'));

        var previous = await Previous("1.0.0", Installed("1.0.0"));
        var anomalies = PluginUpdateAnomalyDetector.Detect(previous, Candidate(Flat("1.0.0", 'b'), new string('f', 64)));

        previous.Should().NotBeNull();
        anomalies.Select(a => a.Code).Should().Contain(PluginAnomalyCodes.CodeChangedSameVersion);
    }

    [Fact]
    public async Task A_flat_reinstall_of_the_installed_version_with_the_same_code_raises_nothing_of_the_kind()
    {
        OnDisk("1.0.0", Flat("1.0.0", 'a'));

        var previous = await Previous("1.0.0", Installed("1.0.0"));

        PluginUpdateAnomalyDetector.Detect(previous, Candidate(Flat("1.0.0", 'a'), new string('f', 64)))
            .Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.CodeChangedSameVersion);
    }

    [Fact]
    public async Task A_list_reinstall_compares_the_layer_digest_the_record_holds_with_the_candidates()
    {
        OnDisk("1.0.0", List("1.0.0"));
        var recorded = new string('d', 64);

        var previous = await Previous("1.0.0", Installed("1.0.0", recorded));

        PluginUpdateAnomalyDetector.Detect(previous, Candidate(List("1.0.0"), new string('e', 64)))
            .Select(a => a.Code).Should().Contain(PluginAnomalyCodes.CodeChangedSameVersion);
        PluginUpdateAnomalyDetector.Detect(previous, Candidate(List("1.0.0"), recorded))
            .Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.CodeChangedSameVersion);
    }

    [Fact]
    public async Task A_directory_of_the_candidate_version_that_is_not_the_installed_one_is_not_a_previous_install()
    {
        OnDisk("1.0.0", Flat("1.0.0", 'a'));

        var previous = await Previous("1.0.0", Installed("0.9.0"));

        previous.Should().BeNull("the record names another version, so this directory holds nothing that was installed");
    }

    [Fact]
    public async Task A_list_at_a_version_other_than_the_installed_one_carries_no_digest_that_could_be_compared()
    {
        OnDisk("0.9.0", List("0.9.0"));

        var previous = await Previous("1.0.0", Installed("1.0.0", new string('d', 64)));

        previous!.Version.Should().Be("0.9.0");
        previous.Sha256.Should().BeEmpty("the record's digest belongs to the installed version, not to this one");
    }

    [Fact]
    public async Task A_higher_version_of_another_type_in_the_same_repository_is_not_the_baseline()
    {
        OnDisk("1.0.0", Flat("1.0.0", 'a'));
        var otherDir = Path.Combine(_repoRoot, "2.0.0");
        Directory.CreateDirectory(otherDir);
        File.WriteAllText(
            Path.Combine(otherDir, "reeve-plugin.json"),
            Flat("2.0.0", 'b').Replace(TypeId, "other.plugin", StringComparison.Ordinal));
        var other = new PluginInstallation(Guid.NewGuid(), "other.plugin", "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        var previous = await Previous("1.1.0", Installed("1.0.0"), other);

        previous!.Version.Should().Be("1.0.0");
        previous.PluginTypeId.Should().Be(TypeId);
    }
}
