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
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginMarketplaceServiceApproveGrantTests : IDisposable
{
    private const string PluginTypeId = "acme.lights";
    private const string InstalledVersion = "1.0.0";
    private const string CandidateVersion = "1.1.0";

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase($"approve-grant-{Guid.NewGuid()}").Options);
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly IActivePluginUpdates activeUpdates = Substitute.For<IActivePluginUpdates>();

    public void Dispose() => db.Dispose();

    private static string Manifest(string version, string permissions, string deviceTypes) => $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{version}}",
      "displayName": "Acme lights",
      "dllAssetName": "AcmeLights.dll",
      "sha256": "{{new string('a', 64)}}",
      "permissions": [{{permissions}}],
      "deviceTypes": [{{deviceTypes}}],
      "hosts": ["api.example.com"]
    }
    """;

    private void Seed(string installedPermissions, string installedTypes, string candidatePermissions, string candidateTypes,
        string[] grantedCodes, string[] grantedTypes, string? parkedMissingRequired = null,
        Action<PluginGrant>? afterGrant = null)
    {
        db.PluginRepositories.Add(new PluginRepository(repoId, "registry.example/reeve-plugin-acme-lights", "Acme lights",
            null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, InstalledVersion,
            DateTimeOffset.UnixEpoch, Manifest(InstalledVersion, installedPermissions, installedTypes),
            "registry.example/reeve-plugin-acme-lights:1.0.0", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, CandidateVersion,
            DateTimeOffset.UnixEpoch, Manifest(CandidateVersion, candidatePermissions, candidateTypes),
            "registry.example/reeve-plugin-acme-lights:1.1.0", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        var grant = new PluginGrant(repoId, PluginTypeId, grantedCodes, grantedTypes, ["api.example.com"],
            DateTimeOffset.UnixEpoch, installedVersion: InstalledVersion);
        afterGrant?.Invoke(grant);
        db.PluginGrants.Add(grant);
        db.PluginInstallations.Add(new PluginInstallation(repoId, PluginTypeId, InstalledVersion, actorId, DateTimeOffset.UnixEpoch));
        var sub = new PluginAutoUpdateSubscription(Guid.NewGuid(), PluginTypeId, repoId, InstalledVersion,
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        var anomalies = new List<object> { new { Code = PluginAnomalyCodes.DllNameChanged } };
        if (parkedMissingRequired is not null)
            anomalies.Add(new
            {
                Code = PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason,
                Severity = PluginAnomalySeverity.Warning,
                Candidate = parkedMissingRequired,
            });
        sub.SetPendingApproval(CandidateVersion, System.Text.Json.JsonSerializer.Serialize(anomalies), DateTimeOffset.UnixEpoch);
        db.PluginAutoUpdateSubscriptions.Add(sub);
        db.SaveChanges();
    }

    private readonly IPluginRepositoryService repositoryService = Substitute.For<IPluginRepositoryService>();

    private async Task<InstallPluginFromRepositoryRequest> ApproveAsync()
    {
        InstallPluginFromRepositoryRequest? approved = null;
        repositoryService.InstallAsync(actorId, repoId, Arg.Do<InstallPluginFromRepositoryRequest>(r => approved = r),
                cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new InstallPluginFromRepositoryResponse(PluginTypeId, CandidateVersion, "/p"));
        var marketplace = new PluginMarketplaceService(db, Substitute.For<IAuthorizationService>(), Substitute.For<IAuditWriter>(),
            new FixedClock(DateTimeOffset.UnixEpoch), repositoryService, NullLogger<PluginMarketplaceService>.Instance,
            activeUpdates, null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

        await marketplace.ApproveAutoUpdateAsync(actorId, PluginTypeId, CandidateVersion, cancellationToken: CancellationToken.None);

        return approved!;
    }

    [Fact]
    public async Task Approving_a_parked_update_keeps_withheld_codes_and_device_types_withheld_and_adds_only_the_new_ones()
    {
        Seed(
            installedPermissions: "\"devices.read\", \"devices.control\", \"http.outbound\"",
            installedTypes: "\"Light\", \"Switch\"",
            candidatePermissions: "\"devices.read\", \"devices.control\", \"http.outbound\", \"scenes.control\"",
            candidateTypes: "\"Light\", \"Switch\", \"Climate\"",
            grantedCodes: ["devices.read", "http.outbound"],
            grantedTypes: ["Light"]);

        var approved = await ApproveAsync();

        approved.GrantedPermissions.Should().BeEquivalentTo(["devices.read", "http.outbound", "scenes.control"]);
        approved.GrantedDeviceTypes.Should().BeEquivalentTo(["Light", "Climate"]);
    }

    [Fact]
    public async Task Approving_a_parked_update_grants_a_code_the_candidate_makes_required()
    {
        Seed(
            installedPermissions: "\"devices.read\", \"devices.control\", \"http.outbound\"",
            installedTypes: "\"Light\"",
            candidatePermissions: "\"devices.read\", { \"code\": \"devices.control\", \"required\": true }, \"http.outbound\"",
            candidateTypes: "\"Light\"",
            grantedCodes: ["devices.read", "http.outbound"],
            grantedTypes: ["Light"],
            parkedMissingRequired: "devices.control");

        var approved = await ApproveAsync();

        approved.GrantedPermissions.Should().BeEquivalentTo(["devices.read", "devices.control", "http.outbound"]);
    }

    [Fact]
    public async Task Approving_after_a_required_code_was_withdrawn_since_the_park_refuses_and_installs_nothing()
    {
        Seed(
            installedPermissions: "\"devices.read\", \"devices.control\", \"http.outbound\"",
            installedTypes: "\"Light\"",
            candidatePermissions: "\"devices.read\", { \"code\": \"devices.control\", \"required\": true }, \"http.outbound\"",
            candidateTypes: "\"Light\"",
            grantedCodes: ["devices.read", "http.outbound"],
            grantedTypes: ["Light"]);

        var act = ApproveAsync;

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(AutoUpdateApprovedGrant.ApprovalOutdatedReason);
        await repositoryService.DidNotReceiveWithAnyArgs().InstallAsync(default, default, default!, default);
    }

    [Fact]
    public async Task Approving_while_an_earlier_staging_is_unsettled_starts_from_the_grant_of_the_installed_release()
    {
        Seed(
            installedPermissions: "\"devices.read\", \"devices.control\", \"http.outbound\"",
            installedTypes: "\"Light\", \"Switch\"",
            candidatePermissions: "\"devices.read\", \"devices.control\", \"http.outbound\"",
            candidateTypes: "\"Light\", \"Switch\"",
            grantedCodes: ["devices.read", "http.outbound"],
            grantedTypes: ["Light"],
            afterGrant: grant => grant.SetGrantsForUpdate(
                ["devices.read", "devices.control", "http.outbound"], ["Light", "Switch"], ["api.example.com"],
                CandidateVersion, DateTimeOffset.UnixEpoch));

        var approved = await ApproveAsync();

        approved.GrantedPermissions.Should().BeEquivalentTo(["devices.read", "http.outbound"]);
        approved.GrantedDeviceTypes.Should().BeEquivalentTo(["Light"]);
    }

    [Fact]
    public async Task Approving_an_update_of_a_type_with_two_instances_names_the_one_created_first()
    {
        Seed(
            installedPermissions: "\"devices.read\"",
            installedTypes: "\"Light\"",
            candidatePermissions: "\"devices.read\"",
            candidateTypes: "\"Light\"",
            grantedCodes: ["devices.read"],
            grantedTypes: ["Light"]);
        var newer = new PluginInstance(Guid.Parse("00000000-0000-0000-0000-000000000001"), PluginTypeId, "Newer", true,
            DateTimeOffset.UnixEpoch.AddHours(1));
        var older = new PluginInstance(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), PluginTypeId.ToUpperInvariant(), "Older", true,
            DateTimeOffset.UnixEpoch);
        db.PluginInstances.AddRange(newer, older);
        db.SaveChanges();

        var approved = await ApproveAsync();

        approved.InstanceId.Should().Be(older.Id);
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}
