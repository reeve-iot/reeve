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
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginMarketplaceServiceDbTests : IDisposable
{
    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private readonly ReeveDbContext db;
    private readonly Guid actorId = Guid.NewGuid();

    public PluginMarketplaceServiceDbTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);
    }

    public void Dispose() => db.Dispose();

    private PluginMarketplaceService Service(Reeve.Application.Configuration.IDeploymentCapabilities? capabilities = null)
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
            workloadUpdateReview: null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: capabilities ?? Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);
    }

    private static readonly Reeve.Application.Configuration.IDeploymentCapabilities InstallSwitchedOff =
        Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.PluginInstall);

    public static TheoryData<string> AutoUpdateDecisions => new() { "set-mode", "approve", "reject" };

    private static Task Decide(PluginMarketplaceService service, Guid actorId, string decision, Reeve.Application.Configuration.CapabilityCaller caller) => decision switch
    {
        "set-mode" => service.SetAutoUpdateModeAsync(actorId, "acme", "FollowLatestPatch", default, caller),
        "approve" => service.ApproveAutoUpdateAsync(actorId, "acme", "1.0.0", caller, default),
        "reject" => service.RejectAutoUpdateAsync(actorId, "acme", "1.0.0", caller, default),
        _ => throw new ArgumentOutOfRangeException(nameof(decision)),
    };

    [Theory]
    [MemberData(nameof(AutoUpdateDecisions))]
    public async Task An_auto_update_decision_is_refused_while_plugin_install_is_switched_off(string decision)
    {
        var act = () => Decide(Service(InstallSwitchedOff), actorId, decision, Reeve.Application.Configuration.CapabilityCaller.Actor);

        (await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("plugin-install");
    }

    [Theory]
    [MemberData(nameof(AutoUpdateDecisions))]
    public async Task An_auto_update_decision_is_not_refused_by_the_switch_while_plugin_install_is_on(string decision)
    {
        var act = () => Decide(Service(), actorId, decision, Reeve.Application.Configuration.CapabilityCaller.Actor);

        var thrown = await Record.ExceptionAsync(act);
        thrown.Should().NotBeNull("the type has no subscription and no install record, so the call fails on its own terms")
            .And.NotBeOfType<Reeve.Application.Configuration.CapabilitySwitchedOffException>();
    }

    [Fact]
    public async Task Reading_an_auto_update_subscription_is_not_refused_while_plugin_install_is_switched_off()
    {
        var subscription = await Service(InstallSwitchedOff).GetAutoUpdateSubscriptionAsync(actorId, "acme", default);

        subscription.Should().BeNull();
    }

    private void SeedRepoWithRelease(string slug, string pluginTypeId, bool enabled)
    {
        var repoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(repoId, slug, slug, null, enabled,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        var manifest = $"{{\"pluginTypeId\":\"{pluginTypeId}\",\"displayName\":\"{pluginTypeId}\",\"capabilities\":[\"lighting\"]}}";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, "1.0.0",
            DateTimeOffset.UnixEpoch, manifest, "https://example.com/a.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public async Task SearchAsync_excludes_plugins_whose_owning_repository_is_disabled()
    {
        SeedRepoWithRelease("registry.example/reeve-plugin-enabled", "enabled-plugin", enabled: true);
        SeedRepoWithRelease("registry.example/reeve-plugin-disabled", "disabled-plugin", enabled: false);
        await db.SaveChangesAsync();

        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);

        result.Items.Should().ContainSingle(i => i.Slug == "registry.example/reeve-plugin-enabled");
        result.Items.Should().NotContain(i => i.Slug == "registry.example/reeve-plugin-disabled");
        result.TotalCount.Should().Be(1);
    }

    private Guid SeedRepoWithSemverBugReleases()
    {
        var repoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(repoId, "registry.example/reeve-plugin-matter", "Matter", null,
            true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        const string manifest = "{\"pluginTypeId\":\"matter\",\"displayName\":\"Matter\",\"capabilities\":[\"lighting\"]}";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, "2.7.6",
            new DateTimeOffset(2026, 7, 3, 20, 57, 37, 292, TimeSpan.Zero), manifest,
            "https://example.com/276.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, "2.7.5",
            new DateTimeOffset(2026, 7, 3, 20, 57, 37, 509, TimeSpan.Zero), manifest,
            "https://example.com/275.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        return repoId;
    }

    [Fact]
    public async Task SearchAsync_HigherSemverWins_WhenLowerSemverHasNewerReleasedAtUtc()
    {
        SeedRepoWithSemverBugReleases();
        await db.SaveChangesAsync();

        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);

        result.Items.Should().ContainSingle()
            .Which.LatestVersion.Should().Be("2.7.6",
                "the higher semver must be latest, not the release with a newer (sync-time) ReleasedAtUtc");
    }

    [Fact]
    public async Task GetDetailAsync_SelectsHighestSemver_AndOrdersReleaseHistoryBySemver()
    {
        var repoId = SeedRepoWithSemverBugReleases();
        await db.SaveChangesAsync();

        var detail = await Service().GetDetailAsync(actorId, repoId, default);

        detail.Should().NotBeNull();
        detail!.LatestVersion.Should().Be("2.7.6", "the operator's detail page must offer the highest semver");
        detail.Releases[0].Version.Should().Be("2.7.6", "release history must render newest-semver first");
    }

    private const string WorkloadDigest = "sha256:0000000000000000000000000000000000000000000000000000000000000000";

    private Guid SeedRepoWithDeploymentRelease(string slug, string pluginTypeId)
    {
        var repoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(repoId, slug, slug, null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        var manifest = $$"""
        {
          "pluginTypeId": "{{pluginTypeId}}",
          "displayName": "{{pluginTypeId}}",
          "capabilities": ["lighting"],
          "deployment": {
            "schemaVersion": 1,
            "workloads": [
              {
                "id": "adapter",
                "displayName": "Adapter",
                "image": { "ref": "registry.example.com/reeve/adapter", "digest": "{{WorkloadDigest}}" },
                "kind": "single-node",
                "network": { "hostNetwork": true },
                "privileges": { "capabilities": ["NET_ADMIN"], "runAsRoot": true },
                "health": { "mode": "adapter-session" },
                "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
              }
            ]
          }
        }
        """;
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, "1.0.0",
            DateTimeOffset.UnixEpoch, manifest, "https://example.com/a.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        return repoId;
    }

    [Fact]
    public async Task SearchAsync_carries_the_deployment_summary_for_a_workload_bearing_release()
    {
        SeedRepoWithDeploymentRelease("registry.example/reeve-plugin-matter", "matter");
        await db.SaveChangesAsync();

        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);

        var item = result.Items.Should().ContainSingle().Subject;
        item.Deployment.Should().NotBeNull("a release with a deployment section powers the badge");
        item.Deployment!.HasDeployment.Should().BeTrue();
        item.Deployment.WorkloadKinds.Should().Equal("single-node");
        item.Deployment.Privileges.Should().Equal("capability:NET_ADMIN", "hostNetwork", "runAsRoot");
        item.Deployment.HasUnsupportedPodPatch.Should().BeFalse();
        item.Deployment.CrossRegistry.Should().BeNull("cross-registry is indeterminate at this layer");
    }

    [Fact]
    public async Task SearchAsync_leaves_deployment_null_for_a_release_without_a_deployment_section()
    {
        SeedRepoWithRelease("registry.example/reeve-plugin-plain", "plain-plugin", enabled: true);
        await db.SaveChangesAsync();

        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);

        result.Items.Should().ContainSingle().Which.Deployment.Should().BeNull(
            "a plugin that ships no workloads must render no badge (back-compat)");
    }

    [Fact]
    public async Task GetDetailAsync_carries_the_deployment_summary()
    {
        var repoId = SeedRepoWithDeploymentRelease("registry.example/reeve-plugin-matter", "matter");
        await db.SaveChangesAsync();

        var detail = await Service().GetDetailAsync(actorId, repoId, default);

        detail!.Deployment.Should().NotBeNull();
        detail.Deployment!.WorkloadKinds.Should().Equal("single-node");
        detail.Deployment.Privileges.Should().Contain("capability:NET_ADMIN");
    }

    [Fact]
    public async Task GetDetailAsync_leaves_deployment_null_for_a_plain_plugin()
    {
        SeedRepoWithRelease("registry.example/reeve-plugin-plain", "plain-plugin", enabled: true);
        await db.SaveChangesAsync();
        var repoId = await db.PluginRepositories.Select(r => r.Id).FirstAsync();

        var detail = await Service().GetDetailAsync(actorId, repoId, default);

        detail!.Deployment.Should().BeNull();
    }

    private (string PluginTypeId, Guid InstalledRepoId, Guid ForeignRepoId) SeedInstalledInstanceWithArbitraryReleases()
    {
        const string pluginTypeId = "acme.widget";

        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, pluginTypeId, "Acme Widget", true, DateTimeOffset.UnixEpoch));

        var installedRepoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(installedRepoId, "registry.example/reeve-plugin-widget",
            "Widget", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginInstallations.Add(new PluginInstallation(
            installedRepoId, "acme.unrelated-decoy", "7.7.7", Guid.NewGuid(), DateTimeOffset.UnixEpoch));

        db.PluginGrants.Add(new PluginGrant(installedRepoId, pluginTypeId,
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: "9.9.9-stale-grant"));
        db.PluginInstallations.Add(new PluginInstallation(
            installedRepoId, pluginTypeId, "2.0.1", Guid.NewGuid(), DateTimeOffset.UnixEpoch));

        var foreignRepoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(foreignRepoId, "registry.other/reeve-plugin-widget-fork",
            "Widget Fork", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        var manifest = $"{{\"pluginTypeId\":\"{pluginTypeId}\",\"displayName\":\"Widget\",\"capabilities\":[\"lighting\"]}}";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), foreignRepoId, "9.9.9",
            DateTimeOffset.UnixEpoch, manifest, "https://other.example/9.9.9.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), installedRepoId, "2.0.0",
            DateTimeOffset.UnixEpoch, manifest, "https://example.com/2.0.0.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));

        return (pluginTypeId, installedRepoId, foreignRepoId);
    }

    private Guid SeedInstalledInstanceWithGrantButNoSubscription(string installedVersion)
    {
        const string pluginTypeId = "acme.spotify";
        var repoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(repoId, "registry.example/reeve-plugin-spotify",
            "Spotify", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        var manifest = $"{{\"pluginTypeId\":\"{pluginTypeId}\",\"displayName\":\"Spotify\",\"capabilities\":[\"output\"]}}";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, installedVersion,
            DateTimeOffset.UnixEpoch, manifest, "https://example.com/a.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));

        db.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), pluginTypeId, "Spotify", true, DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(repoId, pluginTypeId,
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: "1.0.0-stale-grant"));
        db.PluginInstallations.Add(new PluginInstallation(
            repoId, pluginTypeId, installedVersion, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        return repoId;
    }

    [Fact]
    public async Task GetDetailAsync_reports_CurrentVersion_from_the_installation_record_when_auto_update_is_off()
    {
        var repoId = SeedInstalledInstanceWithGrantButNoSubscription("2.0.1");
        await db.SaveChangesAsync();

        var detail = await Service().GetDetailAsync(actorId, repoId, default);

        var instance = detail!.InstalledInstances.Should().ContainSingle().Subject;
        instance.CurrentVersion.Should().Be("2.0.1",
            "with auto-update OFF there is no subscription baseline, so CurrentVersion must fall back to the " +
            "authoritative installed version stamped on the PluginInstallation record — otherwise the panel " +
            "shows 'Version unknown' and offers a spurious re-install of the already-installed version");
        detail.AutoUpdateMode.Should().Be(nameof(PluginAutoUpdateMode.None),
            "the subscription is one decision for the type, and there is none");
    }

    [Fact]
    public async Task The_detail_reports_installed_with_its_version_when_no_instances_remain()
    {
        SeedRepoWithRelease("octocat/detail", "detail-plugin", enabled: true);
        await db.SaveChangesAsync();
        var repositoryId = await db.PluginRepositories.Where(r => r.Slug == "octocat/detail")
            .Select(r => r.Id).FirstAsync();
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "detail-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var detail = await Service().GetDetailAsync(actorId, repositoryId, CancellationToken.None);

        detail!.IsInstalled.Should().BeTrue("the detail page must agree with the card it was opened from");
        detail.InstalledVersion.Should().Be("1.4.2");
        detail.InstalledInstances.Should().BeEmpty("installed and having instances are different things");
    }

    [Fact]
    public async Task SetAutoUpdateModeAsync_baselines_from_installed_version_not_arbitrary_row()
    {
        var (pluginTypeId, installedRepoId, foreignRepoId) = SeedInstalledInstanceWithArbitraryReleases();
        await db.SaveChangesAsync();

        var dto = await Service().SetAutoUpdateModeAsync(
            actorId, pluginTypeId, nameof(PluginAutoUpdateMode.FollowLatestPatch), default);

        dto.BaselineVersion.Should().Be("2.0.1",
            "the subscription baseline must be the ACTUALLY-installed version (PluginInstallation.InstalledVersion), " +
            "not a release row from either repository (2.0.0 or 9.9.9) — otherwise a stable install could be auto-downgraded " +
            "or jumped straight to an unreleased-to-this-instance version");

        var persisted = await db.PluginAutoUpdateSubscriptions
            .SingleAsync(s => s.PluginTypeId == pluginTypeId);
        persisted.BaselineVersion.Should().Be("2.0.1");
        persisted.RepositoryId.Should().Be(installedRepoId,
            "the subscription must track the repository the plugin was actually installed from (the installation " +
            "record's repo), not a foreign repository that merely publishes the same pluginTypeId");
        persisted.RepositoryId.Should().NotBe(foreignRepoId);
    }

    [Fact]
    public async Task Narrowing_the_mode_drops_a_kept_floor_that_lies_outside_the_new_line()
    {
        SeedRepoWithRelease("octocat/narrow", "narrow-plugin", enabled: true);
        await db.SaveChangesAsync();
        var repositoryId = await db.PluginRepositories.Where(r => r.Slug == "octocat/narrow").Select(r => r.Id).FirstAsync();
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "narrow-plugin", "4.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "narrow-plugin", repositoryId, "4.1.0", PluginAutoUpdateMode.FollowLatestMinor,
            DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var dto = await Service().SetAutoUpdateModeAsync(actorId, "narrow-plugin", "FollowLatestPatch", CancellationToken.None);

        dto.BaselineVersion.Should().Be("4.0.0");
    }

    [Fact]
    public async Task The_auto_update_baseline_comes_from_the_installation_record()
    {
        SeedRepoWithRelease("octocat/baseline", "baseline-plugin", enabled: true);
        await db.SaveChangesAsync();
        var repositoryId = await db.PluginRepositories.Where(r => r.Slug == "octocat/baseline").Select(r => r.Id).FirstAsync();
        var instance = new PluginInstance(Guid.NewGuid(), "baseline-plugin", "Baseline", true, DateTimeOffset.UnixEpoch);
        db.PluginInstances.Add(instance);
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "baseline-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        await Service().SetAutoUpdateModeAsync(actorId, "baseline-plugin", "FollowLatestPatch", CancellationToken.None);

        var subscription = await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync();
        subscription.RepositoryId.Should().Be(repositoryId);
        subscription.BaselineVersion.Should().Be("1.4.2",
            "the baseline is the installed version, or a sync can auto-downgrade the plugin");
    }

    [Fact]
    public async Task The_auto_update_baseline_matches_the_installation_record_without_regard_to_case()
    {
        SeedRepoWithRelease("octocat/case", "Case-Plugin", enabled: true);
        await db.SaveChangesAsync();
        var repositoryId = await db.PluginRepositories.Where(r => r.Slug == "octocat/case").Select(r => r.Id).FirstAsync();
        var instance = new PluginInstance(Guid.NewGuid(), "Case-Plugin", "Case", true, DateTimeOffset.UnixEpoch);
        db.PluginInstances.Add(instance);
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "case-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        await Service().SetAutoUpdateModeAsync(actorId, "Case-Plugin", "FollowLatestPatch", CancellationToken.None);

        var subscription = await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync();
        subscription.BaselineVersion.Should().Be("1.4.2",
            "the installation row was written in a different case than the instance's PluginTypeId, and the " +
            "match must be case-insensitive like every other reader of the record");
        subscription.RepositoryId.Should().Be(repositoryId,
            "a case-sensitive filter would drop the installation row and refuse to arm auto-update for a " +
            "plugin that is installed");
    }

    [Fact]
    public async Task The_auto_update_baseline_matches_the_installation_record_when_its_repository_is_disabled()
    {
        SeedRepoWithRelease("octocat/disabled", "disabled-baseline-plugin", enabled: false);
        await db.SaveChangesAsync();
        var repositoryId = await db.PluginRepositories.Where(r => r.Slug == "octocat/disabled").Select(r => r.Id).FirstAsync();
        var instance = new PluginInstance(Guid.NewGuid(), "disabled-baseline-plugin", "Disabled", true, DateTimeOffset.UnixEpoch);
        db.PluginInstances.Add(instance);
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "disabled-baseline-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        await Service().SetAutoUpdateModeAsync(actorId, "disabled-baseline-plugin", "FollowLatestPatch", CancellationToken.None);

        var subscription = await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync();
        subscription.BaselineVersion.Should().Be("1.4.2",
            "a disabled repository still means the plugin is installed, so the baseline must come from its " +
            "installation record");
        subscription.RepositoryId.Should().Be(repositoryId,
            "the installation's repository stays authoritative even though it is currently disabled");
    }

    private Guid SeedInstanceWithNoInstallationRecord(
        string pluginTypeId, params string[] publishedVersions)
    {
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, pluginTypeId, "Orphan", true, DateTimeOffset.UnixEpoch));

        var repoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(repoId, $"registry.other/{pluginTypeId}", "Other", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        var manifest = $"{{\"pluginTypeId\":\"{pluginTypeId}\",\"displayName\":\"Orphan\",\"capabilities\":[\"lighting\"]}}";
        foreach (var version in publishedVersions)
        {
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, version,
                DateTimeOffset.UnixEpoch, manifest, $"https://other.example/{version}.dll", new string('a', 64),
                isYanked: false, DateTimeOffset.UnixEpoch));
        }

        return repoId;
    }

    [Fact]
    public async Task SetAutoUpdateModeAsync_refuses_when_no_installation_record_names_the_source()
    {
        SeedInstanceWithNoInstallationRecord("acme.orphan", "1.0.0", "1.0.5");
        await db.SaveChangesAsync();

        var act = () => Service().SetAutoUpdateModeAsync(
            actorId, "acme.orphan", nameof(PluginAutoUpdateMode.FollowLatestPatch), default);

        await act.Should().ThrowAsync<InvalidOperationException>(
            "with nothing recording what this host installed, baselining off the newest PUBLISHED release " +
            "(1.0.5) parks the floor above the running version, so the sync never finds anything newer and " +
            "auto-update silently does nothing while the operator believes it is on");
        db.PluginAutoUpdateSubscriptions.Should().BeEmpty("a refused subscribe must leave no row behind");
    }

    private void SeedRepository(Guid repositoryId) =>
        db.PluginRepositories.Add(new PluginRepository(repositoryId, $"registry.example/reeve-plugin-{repositoryId:N}",
            "Plugin", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));

    [Fact]
    public async Task SetAutoUpdateModeAsync_refuses_a_plugin_whose_repository_was_removed()
    {
        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "acme.orphaned-source", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var act = () => Service().SetAutoUpdateModeAsync(
            actorId, "acme.orphaned-source", nameof(PluginAutoUpdateMode.FollowLatestPatch), default);

        await act.Should().ThrowAsync<InvalidOperationException>(
            "the record still names the removed repository, and a subscription to it can never be saved");
        db.PluginAutoUpdateSubscriptions.Should().BeEmpty("a refused subscribe must leave no row behind");
    }

    [Fact]
    public async Task SetAutoUpdateModeAsync_refuses_a_bundled_plugin_instead_of_letting_a_repository_capture_it()
    {
        const string pluginTypeId = "reeve.bundled";
        var publishingRepoId = SeedInstanceWithNoInstallationRecord(pluginTypeId, "3.0.0");
        db.PluginGrants.Add(new PluginGrant(PluginGrant.BundledRepositoryId, pluginTypeId,
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: "1.0.0"));
        await db.SaveChangesAsync();

        var act = () => Service().SetAutoUpdateModeAsync(
            actorId, pluginTypeId, nameof(PluginAutoUpdateMode.FollowLatestMinor), default);

        await act.Should().ThrowAsync<InvalidOperationException>(
            "a bundled plugin ships with the host and has no marketplace source, so ANY repository the " +
            $"subscription could name is foreign by construction — {publishingRepoId} merely republishes the " +
            "type id, and subscribing to it arms a swap of host-shipped code for a third party's artifact");
        db.PluginAutoUpdateSubscriptions.Should().BeEmpty("a refused subscribe must leave no row behind");
    }

    [Fact]
    public async Task SetAutoUpdateModeAsync_refuses_a_grant_whose_installed_version_is_not_a_semver()
    {
        const string pluginTypeId = "acme.overlong";
        SeedInstanceWithNoInstallationRecord(pluginTypeId, "2.0.0");
        var installedRepoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(installedRepoId, "registry.example/overlong", "Overlong", null,
            true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(installedRepoId, pluginTypeId,
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: new string('9', 120)));
        await db.SaveChangesAsync();

        var act = () => Service().SetAutoUpdateModeAsync(
            actorId, pluginTypeId, nameof(PluginAutoUpdateMode.FollowLatestPatch), default);

        await act.Should().ThrowAsync<InvalidOperationException>(
            "the grant carries a version no SemVer parse accepts, so a baseline built from it is dead " +
            "on arrival — and reaching past it to a release row hands the subscription a version and a " +
            "repository this host never installed");
        db.PluginAutoUpdateSubscriptions.Should().BeEmpty("a refused subscribe must leave no row behind");
    }

    [Fact]
    public async Task SetAutoUpdateModeAsync_can_still_disarm_an_existing_subscription_with_no_installation_record()
    {
        const string pluginTypeId = "acme.armed";
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, pluginTypeId, "Armed", true, DateTimeOffset.UnixEpoch));
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(Guid.NewGuid(), pluginTypeId,
            Guid.NewGuid(), "1.0.0", PluginAutoUpdateMode.FollowLatestPatch, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var dto = await Service().SetAutoUpdateModeAsync(
            actorId, pluginTypeId, nameof(PluginAutoUpdateMode.None), default);

        dto.Mode.Should().Be(nameof(PluginAutoUpdateMode.None));
        var persisted = await db.PluginAutoUpdateSubscriptions.SingleAsync(s => s.PluginTypeId == pluginTypeId);
        persisted.Mode.Should().Be(PluginAutoUpdateMode.None,
            "an ARMED subscription must always be disarmable: resolving a source the mode change never uses " +
            "would let a vanished record or a pruned repository trap auto-update in the on position");
    }

    [Fact]
    public async Task SetAutoUpdateModeAsync_picks_the_precedence_winner_when_two_records_name_a_version()
    {
        const string pluginTypeId = "acme.twice";
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, pluginTypeId, "Twice", true, DateTimeOffset.UnixEpoch));

        var staleRepoId = Guid.NewGuid();
        db.PluginInstallations.Add(new PluginInstallation(
            staleRepoId, pluginTypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        var currentRepoId = Guid.NewGuid();
        SeedRepository(currentRepoId);
        db.PluginInstallations.Add(new PluginInstallation(
            currentRepoId, pluginTypeId, "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddYears(1)));
        await db.SaveChangesAsync();

        var dto = await Service().SetAutoUpdateModeAsync(
            actorId, pluginTypeId, nameof(PluginAutoUpdateMode.FollowLatestPatch), default);

        dto.BaselineVersion.Should().Be("2.0.0");
        var persisted = await db.PluginAutoUpdateSubscriptions.SingleAsync(s => s.PluginTypeId == pluginTypeId);
        persisted.RepositoryId.Should().Be(currentRepoId,
            "two records naming a version must be resolved by PluginInstallationPrecedence — the most recently " +
            "updated one — never by the order the rows happen to come back in");
        persisted.RepositoryId.Should().NotBe(staleRepoId);
    }

    [Fact]
    public async Task SetAutoUpdateModeAsync_arms_a_type_that_has_no_instance()
    {
        SeedRepoWithRelease("octocat/instanceless", "instanceless-plugin", enabled: true);
        await db.SaveChangesAsync();
        var repositoryId = await db.PluginRepositories.Where(r => r.Slug == "octocat/instanceless")
            .Select(r => r.Id).FirstAsync();
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "instanceless-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var dto = await Service().SetAutoUpdateModeAsync(
            actorId, "instanceless-plugin", nameof(PluginAutoUpdateMode.FollowLatestPatch), default);

        dto.PluginTypeId.Should().Be("instanceless-plugin");
        dto.BaselineVersion.Should().Be("1.4.2");
        var persisted = await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync();
        persisted.RepositoryId.Should().Be(repositoryId,
            "an installed type is followable whether or not the operator has created an instance of it");
    }

    [Fact]
    public async Task GetAutoUpdateSubscriptionAsync_matches_the_type_id_without_regard_to_case()
    {
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "Case-Plugin", Guid.NewGuid(), "1.0.0",
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var dto = await Service().GetAutoUpdateSubscriptionAsync(actorId, "case-plugin", default);

        dto.Should().NotBeNull("the unique index folds case, so a case-sensitive read would miss its own row");
        dto!.Mode.Should().Be(nameof(PluginAutoUpdateMode.FollowLatestMinor));
    }

    [Fact]
    public async Task SetAutoUpdateModeAsync_repoints_an_existing_subscription_at_the_repository_that_now_speaks()
    {
        const string pluginTypeId = "moved-plugin";
        var oldRepoId = Guid.NewGuid();
        var newRepoId = Guid.NewGuid();
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), pluginTypeId, oldRepoId, "1.0.0",
            PluginAutoUpdateMode.FollowLatestPatch, DateTimeOffset.UnixEpoch));
        SeedRepository(newRepoId);
        db.PluginInstallations.Add(new PluginInstallation(
            newRepoId, pluginTypeId, "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        await Service().SetAutoUpdateModeAsync(
            actorId, pluginTypeId, nameof(PluginAutoUpdateMode.FollowLatestMinor), default);

        var persisted = await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync();
        persisted.RepositoryId.Should().Be(newRepoId,
            "the sync installs from the subscription's repository, so a stale one follows a source nothing installed");
        persisted.BaselineVersion.Should().Be("1.0.0",
            "the baseline is what IS installed here, which no change of source alters");
    }

    [Fact]
    public async Task GetDetailAsync_reports_the_auto_update_mode_for_a_type_with_no_instance()
    {
        SeedRepoWithRelease("octocat/mode", "mode-plugin", enabled: true);
        await db.SaveChangesAsync();
        var repositoryId = await db.PluginRepositories.Where(r => r.Slug == "octocat/mode")
            .Select(r => r.Id).FirstAsync();
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "mode-plugin", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "mode-plugin", repositoryId, "1.0.0",
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var detail = await Service().GetDetailAsync(actorId, repositoryId, default);

        detail!.InstalledInstances.Should().BeEmpty();
        detail.AutoUpdateMode.Should().Be(nameof(PluginAutoUpdateMode.FollowLatestMinor),
            "the control this feeds is the only way to disarm the subscription, and it renders from this field");
    }

    private Guid SeedRepositoryWithRelease(string slug, string pluginTypeId, string version)
    {
        var repoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(repoId, slug, slug, null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        var manifest = $"{{\"pluginTypeId\":\"{pluginTypeId}\",\"displayName\":\"{pluginTypeId}\",\"capabilities\":[\"lighting\"]}}";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, version,
            DateTimeOffset.UnixEpoch, manifest, "https://example.com/a.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        return repoId;
    }

    [Fact]
    public async Task SearchAsync_ReturnsInstalledVersion_FromPluginInstallation()
    {
        var repoId = SeedRepositoryWithRelease("acme/foo", "acme.foo", "1.1.0");
        db.PluginInstallations.Add(new PluginInstallation(
            repoId, "acme.foo", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);

        var item = result.Items.Should().ContainSingle().Subject;
        item.IsInstalled.Should().BeTrue();
        item.InstalledVersion.Should().Be("1.0.0");
        item.LatestVersion.Should().Be("1.1.0");
    }

    [Fact]
    public async Task SearchAsync_ReturnsNullInstalledVersion_WhenNotInstalled()
    {
        SeedRepositoryWithRelease("acme/bar", "acme.bar", "1.1.0");
        await db.SaveChangesAsync();

        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);

        var item = result.Items.Should().ContainSingle().Subject;
        item.IsInstalled.Should().BeFalse();
        item.InstalledVersion.Should().BeNull();
    }

    [Fact]
    public async Task A_plugin_with_no_instances_left_is_still_reported_as_installed()
    {
        SeedRepoWithRelease("octocat/camera", "camera-plugin", enabled: true);
        await db.SaveChangesAsync();
        var repositoryId = await db.PluginRepositories.Where(r => r.Slug == "octocat/camera").Select(r => r.Id).FirstAsync();

        db.PluginGrants.Add(new PluginGrant(repositoryId, "camera-plugin",
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: "9.9.9-stale"));

        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "camera-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var page = await Service().SearchAsync(actorId, null, Array.Empty<string>(), null, PluginMarketplaceSort.Name, 1, 20, CancellationToken.None);

        var item = page.Items.Single(i => i.Slug == "octocat/camera");
        item.IsInstalled.Should().BeTrue("deleting the last instance does not uninstall the plugin");
        item.InstalledVersion.Should().Be("1.4.2", "the installation record is authoritative, not a stale grant");
    }

    [Fact]
    public async Task A_plugin_that_was_never_installed_is_not_reported_as_installed()
    {
        SeedRepoWithRelease("octocat/never", "never-plugin", enabled: true);
        await db.SaveChangesAsync();

        var page = await Service().SearchAsync(actorId, null, Array.Empty<string>(), null, PluginMarketplaceSort.Name, 1, 20, CancellationToken.None);

        page.Items.Single(i => i.Slug == "octocat/never").IsInstalled.Should().BeFalse();
    }

    [Fact]
    public async Task InstalledVersion_is_found_even_when_the_installation_row_disagrees_in_case_with_the_manifest()
    {
        SeedRepoWithRelease("octocat/casing", "Camera-Plugin-X", enabled: true);
        await db.SaveChangesAsync();
        var repositoryId = await db.PluginRepositories.Where(r => r.Slug == "octocat/casing").Select(r => r.Id).FirstAsync();
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "camera-plugin-x", "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var page = await Service().SearchAsync(actorId, null, Array.Empty<string>(), null, PluginMarketplaceSort.Name, 1, 20, CancellationToken.None);

        var item = page.Items.Single(i => i.Slug == "octocat/casing");
        item.IsInstalled.Should().BeTrue();
        item.InstalledVersion.Should().Be("2.0.0",
            "the version lookup must match the type id case-insensitively, like every other reader of it");
    }

    [Fact]
    public async Task A_plugin_with_a_grant_and_a_running_instance_but_no_record_is_not_reported_as_installed()
    {
        var repositoryId = SeedRepositoryWithRelease("acme/ghost", "acme.ghost", "1.1.0");
        db.PluginGrants.Add(new PluginGrant(repositoryId, "acme.ghost",
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: "1.0.0"));
        db.PluginInstances.Add(new PluginInstance(
            Guid.NewGuid(), "acme.ghost", "Ghost", true, DateTimeOffset.UnixEpoch));
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "acme.other", "9.9.9", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var result = await Service().SearchAsync(actorId, null, Array.Empty<string>(),
            null, PluginMarketplaceSort.Name, 1, 30, default);

        var item = result.Items.Should().ContainSingle().Subject;
        item.IsInstalled.Should().BeFalse("a grant and a live instance are not the record");
        item.InstalledVersion.Should().BeNull("the stale grant's version must not leak onto the card");
    }

    [Fact]
    public async Task Only_the_repository_a_type_was_installed_from_shows_it_installed()
    {
        var sourceRepoId = SeedRepositoryWithRelease("octocat/source", "shared-plugin", "1.4.2");
        var mirrorRepoId = SeedRepositoryWithRelease("octocat/mirror", "shared-plugin", "1.5.0");
        db.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), "shared-plugin", "Shared", true, DateTimeOffset.UnixEpoch));
        db.PluginInstallations.Add(new PluginInstallation(
            sourceRepoId, "shared-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var source = await Service().GetDetailAsync(actorId, sourceRepoId, CancellationToken.None);
        var mirror = await Service().GetDetailAsync(actorId, mirrorRepoId, CancellationToken.None);
        var cards = (await Service().SearchAsync(actorId, null, Array.Empty<string>(), null, PluginMarketplaceSort.Name, 1, 30, default)).Items;

        source!.IsInstalled.Should().BeTrue();
        source.InstalledInstances.Should().ContainSingle();
        mirror!.IsInstalled.Should().BeFalse(
            "another repository declaring the type is a source switch, never an ordinary update of the installed plugin");
        mirror.InstalledVersion.Should().BeNull();
        mirror.InstalledInstances.Should().BeEmpty("the mirror's card must not offer to update the running instances");
        mirror.InstalledFrom.Should().NotBeNull("the mirror offers a source switch, not a first install");
        mirror.InstalledFrom!.RepositoryId.Should().Be(sourceRepoId);
        mirror.InstalledFrom.Slug.Should().Be("octocat/source");
        mirror.InstalledFrom.InstalledVersion.Should().Be("1.4.2");
        mirror.InstalledFrom.Instances.Should().ContainSingle(i => i.DisplayName == "Shared");
        source.InstalledFrom.Should().BeNull();
        cards.Single(c => c.RepositoryId == mirrorRepoId).IsInstalled.Should().BeFalse();
        cards.Single(c => c.RepositoryId == mirrorRepoId).InstalledFromRepositoryId.Should().Be(sourceRepoId);
        cards.Single(c => c.RepositoryId == sourceRepoId).IsInstalled.Should().BeTrue();
        cards.Single(c => c.RepositoryId == sourceRepoId).InstalledFromRepositoryId.Should().BeNull();
    }

    [Fact]
    public async Task The_detail_is_not_installed_when_the_only_record_is_for_another_type()
    {
        var repositoryId = SeedRepositoryWithRelease("octocat/lonely", "lonely-plugin", "1.1.0");
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "other-plugin", "9.9.9", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var detail = await Service().GetDetailAsync(actorId, repositoryId, CancellationToken.None);

        detail!.IsInstalled.Should().BeFalse("a record for another type is not this plugin's installation");
        detail.InstalledVersion.Should().BeNull();
    }

    [Theory]
    [InlineData("1.0.0", true)]
    [InlineData(null, true)]
    [InlineData("1.1.0", false)]
    public async Task A_card_from_an_index_reads_its_own_entry_and_is_yanked_only_when_the_entry_yanks_the_version_it_offers(
        string? yankedVersion, bool yanked)
    {
        var index = new ResourceIndex(Guid.NewGuid(), "Official", "https://index.example/index.json", "main", 100, null, actorId, DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), index.Id, "plugin", "matter", "oci", null,
            "registry.example/reeve/reeve-plugin-matter:1.0.0", yankedVersion, null, yanked: true, reason: null, DateTimeOffset.UnixEpoch));
        var repoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(repoId, "registry.example/reeve/reeve-plugin-matter", "matter", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch, ownerIndexId: index.Id));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, "1.0.0", DateTimeOffset.UnixEpoch,
            "{\"pluginTypeId\":\"matter\",\"displayName\":\"Matter\",\"capabilities\":[\"lighting\"]}",
            "https://example.com/a.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var card = (await Service().SearchAsync(actorId, null, Array.Empty<string>(), null, PluginMarketplaceSort.Name, 1, 30, default))
            .Items.Single();

        card.Origin.Should().Be("index:Official");
        card.LatestVersion.Should().Be("1.0.0");
        card.Yanked.Should().Be(yanked);
    }

    [Fact]
    public async Task An_installed_plugin_whose_versions_are_all_yanked_keeps_its_detail_page()
    {
        var repoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(repoId, "registry.example/reeve/reeve-plugin-matter", "matter", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, "1.0.0", DateTimeOffset.UnixEpoch,
            "{\"pluginTypeId\":\"matter\",\"displayName\":\"Matter\",\"capabilities\":[\"lighting\"]}",
            "https://example.com/a.dll", new string('a', 64), isYanked: true, DateTimeOffset.UnixEpoch));
        db.PluginInstallations.Add(new PluginInstallation(repoId, "matter", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var detail = await Service().GetDetailAsync(actorId, repoId, CancellationToken.None);

        detail.Should().NotBeNull();
        detail!.IsInstalled.Should().BeTrue();
        detail.InstalledVersion.Should().Be("1.0.0");
        detail.Releases.Should().BeEmpty("a yanked version is not offered");
    }

    [Fact]
    public async Task A_plugin_whose_versions_are_all_yanked_and_that_is_not_installed_has_no_detail_page()
    {
        var repoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(repoId, "registry.example/reeve/reeve-plugin-matter", "matter", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, "1.0.0", DateTimeOffset.UnixEpoch,
            "{\"pluginTypeId\":\"matter\",\"displayName\":\"Matter\",\"capabilities\":[\"lighting\"]}",
            "https://example.com/a.dll", new string('a', 64), isYanked: true, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        (await Service().GetDetailAsync(actorId, repoId, CancellationToken.None)).Should().BeNull();
    }
}
