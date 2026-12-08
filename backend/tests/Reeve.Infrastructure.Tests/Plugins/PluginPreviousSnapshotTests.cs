using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Plugins;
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

    private static readonly string Ed25519Signature = Convert.ToBase64String(new byte[64]);

    private static string FlatSigned(string version, string signature) =>
        Flat(version, 'a').Replace("\"displayName\"", $"\"signature\":\"{signature}\",\"displayName\"");

    private static string ListSigned(string version, string signature) =>
        List(version).Replace("\"sha256\"", $"\"signature\":\"{signature}\",\"sha256\"");

    private static PluginInstallation InstalledWith(string version, SignatureStatus status)
    {
        var installation = Installed(version);
        installation.SetSignature(status, status == SignatureStatus.Verified ? FillerKey.Of(1) : null);
        return installation;
    }

    private static PluginSnapshot CandidateWith(string version, SignatureStatus status, string? key = null) =>
        new(TypeId, Entry, null, status, key, [], version, new string('a', 64));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_release_that_dropped_its_signature_after_the_retired_algorithm_walk_back_still_raises_the_critical_anomaly(bool buildsList)
    {
        OnDisk("1.0.0", buildsList ? ListSigned("1.0.0", Ed25519Signature) : FlatSigned("1.0.0", Ed25519Signature));

        var previous = await Previous("1.1.0", InstalledWith("1.0.0", SignatureStatus.VerificationFailed));
        var anomalies = PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned));

        previous.Should().NotBeNull();
        anomalies.Should().Contain(a => a.Code == PluginAnomalyCodes.SignatureDropped && a.Severity == PluginAnomalySeverity.Critical);
    }

    [Fact]
    public async Task A_walked_back_release_updated_to_a_verified_one_raises_no_signature_anomaly()
    {
        OnDisk("1.0.0", FlatSigned("1.0.0", Ed25519Signature));

        var previous = await Previous("1.1.0", InstalledWith("1.0.0", SignatureStatus.VerificationFailed));
        var anomalies = PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Verified, FillerKey.Of(2)));

        anomalies.Select(a => a.Code).Should().NotContain([PluginAnomalyCodes.SignatureDropped, PluginAnomalyCodes.SigningKeyChanged]);
    }

    [Fact]
    public async Task A_previously_unsigned_release_raises_no_dropped_signature_anomaly()
    {
        OnDisk("1.0.0", Flat("1.0.0", 'a'));

        var previous = await Previous("1.1.0", InstalledWith("1.0.0", SignatureStatus.Unsigned));

        PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned))
            .Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.SignatureDropped);
    }

    [Theory]
    [InlineData(SignatureStatus.Unsigned)]
    [InlineData(SignatureStatus.VerificationFailed)]
    [InlineData(SignatureStatus.Verified)]
    public async Task A_pre_split_release_counts_as_signed_whatever_verdict_the_record_holds(SignatureStatus recorded)
    {
        OnDisk("1.0.0", FlatSigned("1.0.0", Ed25519Signature));

        var previous = await Previous("1.1.0", InstalledWith("1.0.0", recorded));

        previous!.SignedUnderRetiredAlgorithm.Should().BeTrue();
        PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned))
            .Should().Contain(a => a.Code == PluginAnomalyCodes.SignatureDropped && a.Severity == PluginAnomalySeverity.Critical);
    }

    [Fact]
    public async Task The_baseline_survives_the_load_that_rewrites_the_verdict_of_a_plugin_no_key_accepts()
    {
        var manifest = FlatSigned("1.0.0", Ed25519Signature).Replace("\"displayName\"", "\"signedBy\":\"acme\",\"displayName\"", StringComparison.Ordinal);
        OnDisk("1.0.0", manifest);
        var officialOnly = new[] { new SigningKeyCandidate(FillerKey.Of(7), "reeve") };
        var dir = Path.Combine(_repoRoot, "1.0.0");
        File.WriteAllBytes(Path.Combine(dir, Entry), [1, 2, 3]);

        var loaded = PluginSignatureVerifier.VerifyBuild(Path.Combine(dir, Entry), manifest, null, Ed25519Signature, "acme", officialOnly);
        var previous = await Previous("1.1.0", InstalledWith("1.0.0", loaded.Status));

        loaded.Status.Should().Be(SignatureStatus.Unsigned);
        PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned))
            .Should().Contain(a => a.Code == PluginAnomalyCodes.SignatureDropped);
    }

    [Fact]
    public void A_pre_split_install_whose_files_are_gone_is_read_from_the_manifest_the_record_holds()
    {
        var record = InstalledWith("1.0.0", SignatureStatus.Unsigned);

        var previous = PluginRepositoryService.SnapshotOfRetiredRecord(
            FlatSigned("1.0.0", Ed25519Signature), [record], TypeId, NullLogger.Instance);

        previous!.SignedUnderRetiredAlgorithm.Should().BeTrue();
        previous.Version.Should().Be("1.0.0");
        PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned))
            .Should().Contain(a => a.Code == PluginAnomalyCodes.SignatureDropped && a.Severity == PluginAnomalySeverity.Critical);
    }

    [Fact]
    public void A_record_manifest_that_is_not_pre_split_gives_no_snapshot_of_its_own()
    {
        var record = InstalledWith("1.0.0", SignatureStatus.Verified);

        PluginRepositoryService.SnapshotOfRetiredRecord(Flat("1.0.0", 'a'), [record], TypeId, NullLogger.Instance)
            .Should().BeNull();
        PluginRepositoryService.SnapshotOfRetiredRecord(null, [record], TypeId, NullLogger.Instance).Should().BeNull();
    }

    [Fact]
    public async Task A_hand_edited_manifest_that_cannot_be_stripped_is_skipped_not_thrown_on()
    {
        OnDisk("1.0.0", FlatSigned("1.0.0", Ed25519Signature).Replace("\"displayName\"", "\"signature\":\"x\",\"displayName\"", StringComparison.Ordinal));

        var previous = await Previous("1.1.0", InstalledWith("1.0.0", SignatureStatus.Unsigned));

        previous.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_candidate_release_carrying_a_retired_signature_is_refused_with_the_named_reason(bool buildsList)
    {
        var failure = Assert.Throws<PluginInstallFailedException>(
            () => PluginRepositoryService.ParseManifest(buildsList ? ListSigned("1.0.0", Ed25519Signature) : FlatSigned("1.0.0", Ed25519Signature)));

        failure.Reason.Should().Be("signature_retired");
        PluginRepositoryService.ParseManifest(Flat("1.0.0", 'a')).PluginTypeId.Should().Be(TypeId);
    }

    [Fact]
    public async Task A_walked_back_release_whose_manifest_never_carried_a_signature_raises_no_dropped_signature_anomaly()
    {
        OnDisk("1.0.0", Flat("1.0.0", 'a'));

        var previous = await Previous("1.1.0", InstalledWith("1.0.0", SignatureStatus.VerificationFailed));

        PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned))
            .Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.SignatureDropped);
    }

    [Fact]
    public async Task A_previously_verified_release_that_drops_its_signature_still_raises_the_critical_anomaly()
    {
        OnDisk("1.0.0", Flat("1.0.0", 'a'));

        var previous = await Previous("1.1.0", InstalledWith("1.0.0", SignatureStatus.Verified));

        PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned))
            .Should().Contain(a => a.Code == PluginAnomalyCodes.SignatureDropped);
    }
}
