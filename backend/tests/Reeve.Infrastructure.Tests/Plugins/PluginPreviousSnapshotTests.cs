using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginPreviousSnapshotTests
{
    private const string Entry = "Reeve.Plugins.Fixture.dll";
    private const string TypeId = "fixture.plugin";

    private static string Flat(string version, char hash) =>
        $"{{\"pluginTypeId\":\"{TypeId}\",\"version\":\"{version}\",\"displayName\":\"P\",\"dllAssetName\":\"{Entry}\",\"sha256\":\"{new string(hash, 64)}\"}}";

    private static string List(string version) =>
        $"{{\"pluginTypeId\":\"{TypeId}\",\"version\":\"{version}\",\"displayName\":\"P\",\"dllAssetName\":\"{Entry}\",\"builds\":[{{\"targetFramework\":\"net10.0\",\"sha256\":\"{new string('c', 64)}\"}}]}}";

    private static PluginInstallation Installed(string version, string? manifestJson, string? artifactDigest = null)
    {
        var installation = new PluginInstallation(Guid.NewGuid(), TypeId, version, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetArtifactSnapshot(artifactDigest, manifestJson);
        return installation;
    }

    private static async Task<PluginSnapshot?> PreviousAsync(params PluginInstallation[] installations)
    {
        await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.PluginInstallations.AddRange(installations);
        await db.SaveChangesAsync();
        return await new PluginUpdateSnapshots(db, new DbTrustedKeysSource(db), NullLogger<PluginRepositoryService>.Instance)
            .BuildPreviousSnapshotAsync(TypeId, CancellationToken.None);
    }

    private static PluginSnapshot Candidate(string manifestJson, string layerDigest)
    {
        var manifest = PluginReleaseManifest.ParseManifest(manifestJson);
        return new PluginSnapshot(TypeId, Entry, null, SignatureStatus.Unsigned, null, manifest.Capabilities, manifest.Version,
            PluginReleaseManifest.AnomalyDigest(manifest, layerDigest));
    }

    [Fact]
    public async Task A_flat_reinstall_of_the_installed_version_with_different_code_raises_the_same_version_anomaly()
    {
        var previous = await PreviousAsync(Installed("1.0.0", Flat("1.0.0", 'a')));
        var anomalies = PluginUpdateAnomalyDetector.Detect(previous, Candidate(Flat("1.0.0", 'b'), new string('f', 64)));

        previous.Should().NotBeNull();
        anomalies.Select(a => a.Code).Should().Contain(PluginAnomalyCodes.CodeChangedSameVersion);
    }

    [Fact]
    public async Task A_flat_reinstall_of_the_installed_version_with_the_same_code_raises_nothing_of_the_kind()
    {
        var previous = await PreviousAsync(Installed("1.0.0", Flat("1.0.0", 'a')));

        PluginUpdateAnomalyDetector.Detect(previous, Candidate(Flat("1.0.0", 'a'), new string('f', 64)))
            .Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.CodeChangedSameVersion);
    }

    [Fact]
    public async Task A_list_reinstall_compares_the_layer_digest_the_record_holds_with_the_candidates()
    {
        var recorded = new string('d', 64);

        var previous = await PreviousAsync(Installed("1.0.0", List("1.0.0"), recorded));

        PluginUpdateAnomalyDetector.Detect(previous, Candidate(List("1.0.0"), new string('e', 64)))
            .Select(a => a.Code).Should().Contain(PluginAnomalyCodes.CodeChangedSameVersion);
        PluginUpdateAnomalyDetector.Detect(previous, Candidate(List("1.0.0"), recorded))
            .Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.CodeChangedSameVersion);
    }

    private static readonly string Ed25519Signature = Convert.ToBase64String(new byte[64]);

    private static string FlatSigned(string version, string signature) =>
        Flat(version, 'a').Replace("\"displayName\"", $"\"signature\":\"{signature}\",\"displayName\"");

    private static string ListSigned(string version, string signature) =>
        List(version).Replace("\"sha256\"", $"\"signature\":\"{signature}\",\"sha256\"");

    private static PluginInstallation InstalledWith(string version, string manifestJson, SignatureStatus status)
    {
        var installation = Installed(version, manifestJson);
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
        var previous = await PreviousAsync(InstalledWith("1.0.0", buildsList ? ListSigned("1.0.0", Ed25519Signature) : FlatSigned("1.0.0", Ed25519Signature), SignatureStatus.VerificationFailed));
        var anomalies = PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned));

        previous.Should().NotBeNull();
        anomalies.Should().Contain(a => a.Code == PluginAnomalyCodes.SignatureDropped && a.Severity == PluginAnomalySeverity.Critical);
    }

    [Fact]
    public async Task A_walked_back_release_updated_to_a_verified_one_raises_no_signature_anomaly()
    {
        var previous = await PreviousAsync(InstalledWith("1.0.0", FlatSigned("1.0.0", Ed25519Signature), SignatureStatus.VerificationFailed));
        var anomalies = PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Verified, FillerKey.Of(2)));

        anomalies.Select(a => a.Code).Should().NotContain([PluginAnomalyCodes.SignatureDropped, PluginAnomalyCodes.SigningKeyChanged]);
    }

    [Fact]
    public async Task A_previously_unsigned_release_raises_no_dropped_signature_anomaly()
    {
        var previous = await PreviousAsync(InstalledWith("1.0.0", Flat("1.0.0", 'a'), SignatureStatus.Unsigned));

        PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned))
            .Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.SignatureDropped);
    }

    [Theory]
    [InlineData(SignatureStatus.Unsigned)]
    [InlineData(SignatureStatus.VerificationFailed)]
    [InlineData(SignatureStatus.Verified)]
    public async Task A_pre_split_release_counts_as_signed_whatever_verdict_the_record_holds(SignatureStatus recorded)
    {
        var previous = await PreviousAsync(InstalledWith("1.0.0", FlatSigned("1.0.0", Ed25519Signature), recorded));

        previous!.SignedUnderRetiredAlgorithm.Should().BeTrue();
        PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned))
            .Should().Contain(a => a.Code == PluginAnomalyCodes.SignatureDropped && a.Severity == PluginAnomalySeverity.Critical);
    }

    [Fact]
    public async Task A_hand_edited_manifest_that_cannot_be_stripped_is_skipped_not_thrown_on()
    {
        var previous = await PreviousAsync(InstalledWith("1.0.0", FlatSigned("1.0.0", Ed25519Signature).Replace("\"displayName\"", "\"signature\":\"x\",\"displayName\"", StringComparison.Ordinal), SignatureStatus.Unsigned));

        previous.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_candidate_release_carrying_a_retired_signature_is_refused_with_the_named_reason(bool buildsList)
    {
        var failure = Assert.Throws<PluginInstallFailedException>(
            () => PluginReleaseManifest.ParseManifest(buildsList ? ListSigned("1.0.0", Ed25519Signature) : FlatSigned("1.0.0", Ed25519Signature)));

        failure.Reason.Should().Be("signature_retired");
        PluginReleaseManifest.ParseManifest(Flat("1.0.0", 'a')).PluginTypeId.Should().Be(TypeId);
    }

    [Fact]
    public async Task A_walked_back_release_whose_manifest_never_carried_a_signature_raises_no_dropped_signature_anomaly()
    {
        var previous = await PreviousAsync(InstalledWith("1.0.0", Flat("1.0.0", 'a'), SignatureStatus.VerificationFailed));

        PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned))
            .Select(a => a.Code).Should().NotContain(PluginAnomalyCodes.SignatureDropped);
    }

    [Fact]
    public async Task A_previously_verified_release_that_drops_its_signature_still_raises_the_critical_anomaly()
    {
        var previous = await PreviousAsync(InstalledWith("1.0.0", Flat("1.0.0", 'a'), SignatureStatus.Verified));

        PluginUpdateAnomalyDetector.Detect(previous, CandidateWith("1.1.0", SignatureStatus.Unsigned))
            .Should().Contain(a => a.Code == PluginAnomalyCodes.SignatureDropped);
    }
}
