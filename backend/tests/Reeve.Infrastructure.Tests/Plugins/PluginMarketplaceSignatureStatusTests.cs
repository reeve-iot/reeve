using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginMarketplaceSignatureStatusTests : IDisposable
{
    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private const string PublicKey = "cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8=";
    private const string Signature = "2gBM0D1VznpwArP5By6fT8RogNyli9LvjPWj08qMcHAMQp7yXLFMC4rDmHNfx9bU1x93Lsk69imDNKsAdvXhCA==";

    private readonly ReeveDbContext db;
    private readonly Guid actorId = Guid.NewGuid();

    public PluginMarketplaceSignatureStatusTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);
    }

    public void Dispose() => db.Dispose();

    private PluginMarketplaceService Service()
    {
        var authz = Substitute.For<IAuthorizationService>();
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<Reeve.Application.Auditing.AuditEntry>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return new PluginMarketplaceService(
            db,
            authz,
            audit,
            new FixedClock(DateTimeOffset.UnixEpoch),
            Substitute.For<IPluginRepositoryService>(),
            NullLogger<PluginMarketplaceService>.Instance,
            Substitute.For<IActivePluginUpdates>(),
            workloadUpdateReview: null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);
    }

    private Guid SeedRepo(string slug, string pluginTypeId, bool manifestSigned, bool repoKeyConfigured)
    {
        var repoId = Guid.NewGuid();
        var repo = new PluginRepository(repoId, slug, slug, null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch);
        if (repoKeyConfigured)
            repo.SetSigningKey(PublicKey, "reeve");
        db.PluginRepositories.Add(repo);

        var signaturePart = manifestSigned ? $",\"signature\":\"{Signature}\",\"signedBy\":\"reeve\"" : string.Empty;
        var manifest =
            $"{{\"pluginTypeId\":\"{pluginTypeId}\",\"displayName\":\"{pluginTypeId}\",\"capabilities\":[\"input\"]{signaturePart}}}";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, "1.0.1",
            DateTimeOffset.UnixEpoch, manifest, "https://example.com/a.dll", new string('a', 64),
            isYanked: false, DateTimeOffset.UnixEpoch));
        return repoId;
    }

    private async Task<string> SearchStatusAsync(string slug, string pluginTypeId, bool manifestSigned, bool repoKeyConfigured)
    {
        SeedRepo(slug, pluginTypeId, manifestSigned, repoKeyConfigured);
        await db.SaveChangesAsync();
        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);
        return result.Items.Should().ContainSingle().Subject.SignatureStatus;
    }

    [Fact]
    public async Task Search_reports_Signed_only_when_the_repository_key_can_check_the_signature()
    {
        var status = await SearchStatusAsync("registry.example/reeve-plugin-midea", "midea-ac",
            manifestSigned: true, repoKeyConfigured: true);

        status.Should().Be("Signed");
    }

    [Fact]
    public async Task Search_reports_Unverified_for_a_signed_release_whose_repository_has_no_key()
    {
        var status = await SearchStatusAsync("registry.example/reeve-plugin-midea", "midea-ac",
            manifestSigned: true, repoKeyConfigured: false);

        status.Should().Be("Unverified",
            "nothing verified the signature — the install path records Unsigned (key_not_configured), " +
            "so the marketplace must not show the green Signed chip");
    }

    [Fact]
    public async Task Search_reports_Unsigned_when_the_manifest_carries_no_signature()
    {
        var status = await SearchStatusAsync("registry.example/reeve-plugin-plain", "plain",
            manifestSigned: false, repoKeyConfigured: true);

        status.Should().Be("Unsigned");
    }

    [Theory]
    [InlineData(SignatureStatus.VerificationFailed)]
    [InlineData(SignatureStatus.Unsigned)]
    [InlineData(SignatureStatus.Unknown)]
    public async Task An_installed_plugins_chip_is_the_latest_releases_prediction_whatever_the_installation_recorded(
        SignatureStatus installed)
    {
        var repoId = SeedRepo("registry.example/reeve-plugin-midea", "midea-ac", manifestSigned: true, repoKeyConfigured: true);
        var installation = new PluginInstallation(repoId, "midea-ac", "1.0.0", actorId, DateTimeOffset.UnixEpoch);
        installation.SetSignature(installed, null);
        db.PluginInstallations.Add(installation);
        await db.SaveChangesAsync();

        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);
        var detail = await Service().GetDetailAsync(actorId, repoId, default);

        result.Items.Should().ContainSingle().Subject.SignatureStatus.Should().Be("Signed");
        detail!.SignatureStatus.Should().Be("Signed");
    }

    [Fact]
    public async Task A_signed_wasm_release_reports_Signed_although_it_declares_no_entry_dll()
    {
        var repoId = Guid.NewGuid();
        var repo = new PluginRepository(repoId, "registry.example/reeve-plugin-wasmy", "wasmy", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch);
        repo.SetSigningKey(PublicKey, "reeve");
        db.PluginRepositories.Add(repo);
        var manifest = "{\"pluginTypeId\":\"wasmy\",\"displayName\":\"wasmy\",\"loader\":\"wasm\","
            + "\"moduleAssetName\":\"wasmy.wasm\",\"abiVersion\":\"1.0.0\",\"capabilities\":[\"input\"],"
            + $"\"signature\":\"{Signature}\",\"signedBy\":\"reeve\"}}";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, "1.0.1",
            DateTimeOffset.UnixEpoch, manifest, "https://example.com/a.wasm", new string('a', 64),
            isYanked: false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);

        result.Items.Should().ContainSingle().Subject.SignatureStatus.Should().Be("Signed");
    }

    [Theory]
    [InlineData(true, true, "Signed")]
    [InlineData(true, false, "Unverified")]
    [InlineData(false, true, "Unsigned")]
    [InlineData(false, false, "Unsigned")]
    public async Task Detail_reports_the_same_status_as_the_list(bool manifestSigned, bool repoKeyConfigured, string expected)
    {
        var repoId = SeedRepo("registry.example/reeve-plugin-midea", "midea-ac", manifestSigned, repoKeyConfigured);
        await db.SaveChangesAsync();

        var detail = await Service().GetDetailAsync(actorId, repoId, default);

        detail.Should().NotBeNull();
        detail!.SignatureStatus.Should().Be(expected);
    }

    [Fact]
    public async Task A_key_only_PROPOSED_by_an_index_does_not_earn_the_Signed_chip()
    {
        var repoId = SeedRepo("registry.example/reeve-plugin-midea", "midea-ac",
            manifestSigned: true, repoKeyConfigured: false);
        await db.SaveChangesAsync();
        var repo = await db.PluginRepositories.SingleAsync(r => r.Id == repoId);
        repo.SetProposedSigningKey(PublicKey, "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        await db.SaveChangesAsync();

        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);

        result.Items.Should().ContainSingle().Subject.SignatureStatus.Should().Be("Unverified",
            "a proposed key is a candidate the operator has not pinned — nothing can verify with it yet");
    }

    [Theory]
    [InlineData("acme", "Unverified")]
    [InlineData("reeve", "Signed")]
    public async Task Search_offers_a_signed_release_only_the_trusted_keys_its_signer_label_allows(
        string trustedLabel, string expected)
    {
        db.TrustedSigningKeys.Add(new TrustedSigningKey(
            Guid.NewGuid(), PublicKey, trustedLabel, actorId, DateTimeOffset.UnixEpoch, null));
        await db.SaveChangesAsync();

        var status = await SearchStatusAsync("registry.example/reeve-plugin-midea", "midea-ac",
            manifestSigned: true, repoKeyConfigured: false);

        status.Should().Be(expected,
            "a trusted key labelled for another publisher cannot verify this release, so it must not earn the Signed chip");
    }

    [Fact]
    public void Projection_agrees_with_the_install_paths_predicted_status()
    {
        var trusted = new TrustedSigningKey(
            Guid.NewGuid(), PublicKey, "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch, null);

        foreach (var signature in new[] { Signature, null })
        foreach (var (repoKey, trustedKeys) in new (string?, TrustedSigningKey[])[]
                 {
                     (PublicKey, []),
                     (null, [trusted]),
                     (PublicKey, [trusted]),
                     (null, []),
                 })
        {
            var candidates = PluginSigningKeyResolver.Resolve(repoKey, null, TrustedKeysConfigLoader.Build(trustedKeys));
            var hasCandidate = candidates.Count > 0;

            var label = PluginMarketplaceService.ProjectSignatureStatus(signature, hasCandidate);
            var predicted = PluginRepositoryService.PredictSignatureStatus(signature, hasCandidate);

            (label == "Signed").Should().Be(predicted == SignatureStatus.Verified,
                $"label '{label}' must agree with predicted status '{predicted}' for "
                + $"signature={signature is not null}, repoKey={repoKey is not null}, trusted={trustedKeys.Length}");
        }
    }
}
