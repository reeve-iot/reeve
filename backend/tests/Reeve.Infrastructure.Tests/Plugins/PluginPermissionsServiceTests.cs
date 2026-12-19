using System.Collections.Frozen;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.PluginAbstractions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginPermissionsServiceTests : IDisposable
{
    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly FakeClusterBus clusterBus = new();
    private readonly Microsoft.Extensions.Logging.ILogger<PluginPermissionsService> logger =
        Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginPermissionsService>.Instance;
    private readonly IConfigView<PluginTypeState> stateView = Substitute.For<IConfigView<PluginTypeState>>();
    private readonly Guid actor = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private const string TypeId = "acme-foo";

    public PluginPermissionsServiceTests()
    {
        var opts = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"perm-{Guid.NewGuid():N}").Options;
        db = new ReeveDbContext(opts);
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        stateView.TryGet().Returns((PluginTypeState?)null);
    }

    public void Dispose() => db.Dispose();

    private PluginRegistry registry = new(
        new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));

    private PluginPermissionsService Sut(Reeve.Application.Configuration.IDeploymentCapabilities? capabilities = null) => new(db, authz, audit, clock, registry, clusterBus, logger,
        consentEnforcer: null, pluginTypeStateView: stateView,
        deploymentCapabilities: capabilities ?? Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

    [Fact]
    public async Task Update_is_refused_and_changes_nothing_while_plugin_install_is_switched_off()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead });
        var grantsBefore = await db.PluginGrants.AsNoTracking().Select(g => g.GrantedCodesCsv).ToListAsync();
        var off = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.PluginInstall);

        var act = () => Sut(off).UpdatePermissionsAsync(actor, TypeId,
            new UpdatePluginPermissionsRequest(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()));

        (await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("plugin-install");
        (await db.PluginGrants.AsNoTracking().Select(g => g.GrantedCodesCsv).ToListAsync()).Should().Equal(grantsBefore);
        clusterBus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Reading_the_grants_is_not_refused_while_plugin_install_is_switched_off()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead });
        var off = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.PluginInstall);

        var response = await Sut(off).GetPermissionsAsync(actor, TypeId);

        response.PluginTypeId.Should().Be(TypeId);
    }

    [Fact]
    public async Task Update_publishes_a_workload_reconcile_nudge_so_a_revocation_is_acted_on_promptly()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead });

        await Sut().UpdatePermissionsAsync(actor, TypeId,
            new UpdatePluginPermissionsRequest(
                GrantedCodes: Array.Empty<string>(),
                GrantedDeviceTypes: Array.Empty<string>(),
                GrantedHosts: Array.Empty<string>()));

        var nudge = clusterBus.Published.Should()
            .ContainSingle(p => p.Channel == ClusterChannels.WorkloadReconcileRequest,
                "a grant change nudges the leader's workload reconciler").Which;
        nudge.Payload.Should().BeOfType<WorkloadReconcileRequestMessage>()
            .Which.Should().Match<WorkloadReconcileRequestMessage>(m => m.InstanceId == null && m.Reason == "ConsentChanged");
    }

    [Fact]
    public async Task Revoking_the_deploy_code_leaves_the_row_and_takes_the_consent_it_stood_for()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { DeploymentGrantPrecedence.DeployCode });
        db.PluginGrants.Add(new PluginGrant(
            repoId, TypeId,
            grantedCodes: new[] { DeploymentGrantPrecedence.DeployCode },
            grantedDeviceTypes: Array.Empty<string>(),
            grantedHosts: Array.Empty<string>(),
            createdAtUtc: DateTimeOffset.UnixEpoch,
            installedVersion: "1.0.0"));
        await db.SaveChangesAsync();

        DeploymentGrantPrecedence.OrderForConsent(await db.PluginGrants.ToListAsync(), TypeId)
            .Should().ContainSingle("before the PUT this grant is what speaks for the module — the control.");

        await Sut().UpdatePermissionsAsync(actor, TypeId,
            new UpdatePluginPermissionsRequest(
                GrantedCodes: Array.Empty<string>(),
                GrantedDeviceTypes: Array.Empty<string>(),
                GrantedHosts: Array.Empty<string>()));

        var grants = await db.PluginGrants.AsNoTracking().ToListAsync();
        grants.Should().ContainSingle(
            "the PUT narrows the row, it does not delete it — a test that needed it gone would prove nothing.");
        DeploymentGrantPrecedence.Order(grants, TypeId).Should().ContainSingle(
            "the blind ordering still finds it, because a revoked grant still pins the installed version.");
        DeploymentGrantPrecedence.OrderForConsent(grants, TypeId).Should().BeEmpty(
            "and the consent-scoped ordering every reader shares now answers for nobody, which is the revocation.");
    }

    private async Task SeedInstanceAndReleaseAsync(string[] requested, string[]? deviceTypes = null, string[]? required = null, string[]? hosts = null)
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, TypeId, "Acme", isEnabled: false, DateTimeOffset.UnixEpoch));
        var req = new HashSet<string>(required ?? Array.Empty<string>(), StringComparer.Ordinal);
        var effectiveRequested = hosts is { Length: > 0 }
            ? requested.Append(PluginPermissions.HttpOutbound).Distinct(StringComparer.Ordinal).ToArray()
            : requested;
        var manifest = System.Text.Json.JsonSerializer.Serialize(new
        {
            pluginTypeId = TypeId, version = "1.0.0", displayName = "Acme",
            dllAssetName = "AcmeFoo.dll",
            sha256 = "00000000000000000000000000000000000000000000000000000000000000aa",
            permissions = effectiveRequested.Select(p => req.Contains(p) ? (object)new { code = p, required = true } : p).ToArray(),
            deviceTypes = deviceTypes ?? Array.Empty<string>(),
            hosts = hosts ?? Array.Empty<string>(),
        });
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, "1.0.0", DateTimeOffset.UnixEpoch, manifest,
            "https://example/asset.dll",
            "00000000000000000000000000000000000000000000000000000000000000aa",
            isYanked: false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Resolves_repository_from_the_type_and_keys_grant_on_stable_identity()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead });

        var resp = await Sut().GetPermissionsAsync(actor, TypeId);

        resp.RepositoryId.Should().Be(repoId);
        resp.PluginTypeId.Should().Be(TypeId);
    }

    [Fact]
    public async Task Cross_repo_pluginTypeId_collision_resolves_the_repo_the_grant_was_stored_under()
    {
        var repoA = Guid.NewGuid();
        var repoB = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, TypeId, "Acme", isEnabled: false, DateTimeOffset.UnixEpoch));
        string Manifest() => System.Text.Json.JsonSerializer.Serialize(new
        {
            pluginTypeId = TypeId, version = "x", displayName = "Acme", dllAssetName = "AcmeFoo.dll",
            sha256 = "00000000000000000000000000000000000000000000000000000000000000aa",
            permissions = new[] { PluginPermissions.DevicesRead }, deviceTypes = Array.Empty<string>(),
        });
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoA, "1.0.0",
            DateTimeOffset.UnixEpoch, Manifest(), "https://a/asset.dll",
            "00000000000000000000000000000000000000000000000000000000000000aa", isYanked: false, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoB, "2.0.0",
            DateTimeOffset.UnixEpoch.AddDays(1), Manifest(), "https://b/asset.dll",
            "00000000000000000000000000000000000000000000000000000000000000aa", isYanked: false, DateTimeOffset.UnixEpoch.AddDays(1)));
        db.PluginGrants.Add(new PluginGrant(repoA, TypeId,
            new[] { PluginPermissions.DevicesRead }, Array.Empty<string>(), Array.Empty<string>(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var resp = await Sut().GetPermissionsAsync(actor, TypeId);

        resp.RepositoryId.Should().Be(repoA, "resolution prefers the repo the grant was stored under, not the most-recent release");
        resp.Permissions.Single(p => p.Code == PluginPermissions.DevicesRead).Granted.Should().BeTrue("the grant under repoA loads");
    }

    [Fact]
    public async Task Unknown_type_throws_PluginTypeNotFound_rather_than_projecting_an_empty_panel()
    {
        var act = () => Sut().GetPermissionsAsync(actor, "not-a-plugin-anyone-has");
        await act.Should().ThrowAsync<PluginTypeNotFoundException>();
    }

    [Fact]
    public async Task Update_clamps_codes_beyond_requested_to_a_400()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead });
        var act = () => Sut().UpdatePermissionsAsync(actor, TypeId,
            new UpdatePluginPermissionsRequest(
                GrantedCodes: new[] { PluginPermissions.DevicesRead, PluginPermissions.ScenesControl },
                GrantedDeviceTypes: null!, GrantedHosts: null!));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*scenes.control*");
    }

    [Fact]
    public async Task Update_persists_a_valid_within_requested_subset_and_audits()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead, PluginPermissions.ScenesControl });

        var result = await Sut().UpdatePermissionsAsync(actor, TypeId,
            new UpdatePluginPermissionsRequest(
                GrantedCodes: new[] { PluginPermissions.DevicesRead }, GrantedDeviceTypes: null!, GrantedHosts: null!));

        result.Permissions.Single(p => p.Code == PluginPermissions.DevicesRead).Granted.Should().BeTrue();
        result.Permissions.Single(p => p.Code == PluginPermissions.ScenesControl).Granted.Should().BeFalse();

        var grant = await db.PluginGrants.FirstAsync(g => g.RepositoryId == repoId && g.PluginTypeId == TypeId);
        grant.GrantedCodes().Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead });
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(a => a.Action == "plugin.permissions.changed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Get_reports_requested_required_granted_and_missing_required()
    {
        await SeedInstanceAndReleaseAsync(
            requested: new[] { PluginPermissions.DevicesRead, PluginPermissions.DevicesControl },
            required: new[] { PluginPermissions.DevicesControl });
        db.PluginGrants.Add(new PluginGrant(repoId, TypeId,
            new[] { PluginPermissions.DevicesRead }, Array.Empty<string>(), Array.Empty<string>(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var resp = await Sut().GetPermissionsAsync(actor, TypeId);

        var read = resp.Permissions.Single(p => p.Code == PluginPermissions.DevicesRead);
        read.Requested.Should().BeTrue(); read.Granted.Should().BeTrue(); read.Required.Should().BeFalse();
        var control = resp.Permissions.Single(p => p.Code == PluginPermissions.DevicesControl);
        control.Requested.Should().BeTrue(); control.Required.Should().BeTrue(); control.Granted.Should().BeFalse();
        resp.MissingRequiredCodes.Should().BeEquivalentTo(new[] { PluginPermissions.DevicesControl });
    }

    [Fact]
    public async Task Bundled_built_in_resolves_requested_from_the_factory_and_narrowing_works()
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, "reeve.example", "Example Plugin", isEnabled: false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var factory = Substitute.For<IPluginFactory>();
        factory.RequestedPermissions.Returns(new[] { PluginPermissions.DevicesControl, PluginPermissions.DevicesRead });
        factory.RequestedDeviceTypes.Returns(Array.Empty<string>());
        registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["reeve.example"] = factory }, new DiscoveryMatcherIndex([]));

        var resp = await Sut().GetPermissionsAsync(actor, "reeve.example");

        resp.RepositoryId.Should().Be(PluginGrant.BundledRepositoryId);
        resp.Permissions.Select(p => p.Code).Should().BeEquivalentTo(
            new[] { PluginPermissions.DevicesControl, PluginPermissions.DevicesRead },
            "the bundled requested set comes from the factory, not an empty grant row");
        resp.Permissions.Should().NotBeEmpty().And.OnlyContain(p => p.Requested);

        var narrowed = await Sut().UpdatePermissionsAsync(actor, "reeve.example",
            new UpdatePluginPermissionsRequest(GrantedCodes: new[] { PluginPermissions.DevicesRead }, GrantedDeviceTypes: null!, GrantedHosts: null!));
        narrowed.Permissions.Single(p => p.Code == PluginPermissions.DevicesControl).Granted.Should().BeFalse();
        narrowed.Permissions.Single(p => p.Code == PluginPermissions.DevicesRead).Granted.Should().BeTrue();
        var grant = await db.PluginGrants.FirstAsync(g => g.RepositoryId == PluginGrant.BundledRepositoryId && g.PluginTypeId == "reeve.example");
        grant.GrantedCodes().Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead });
    }

    [Fact]
    public async Task GetPermissionsAsync_shows_requested_as_granted_for_a_bundled_type_with_no_grant_row()
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, "reeve.builtin", "Builtin Plugin", isEnabled: false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var factory = Substitute.For<IPluginFactory>();
        factory.RequestedPermissions.Returns(new[] { PluginPermissions.HttpOutbound });
        factory.RequestedDeviceTypes.Returns(Array.Empty<string>());
        registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["reeve.builtin"] = factory }, new DiscoveryMatcherIndex([]));

        var response = await Sut().GetPermissionsAsync(actor, "reeve.builtin", CancellationToken.None);

        response.RepositoryId.Should().Be(PluginGrant.BundledRepositoryId);
        response.Permissions.Single(p => p.Code == PluginPermissions.HttpOutbound).Granted
            .Should().BeTrue("bundled type with no grant row runs at the requested max at runtime — the panel must mirror that");
        response.MissingRequiredCodes.Should().BeEmpty();
        (await db.PluginGrants.AnyAsync(g => g.RepositoryId == PluginGrant.BundledRepositoryId)).Should().BeFalse(
            "the synthetic grant is projection-only and must never be written to the database");
    }

    [Fact]
    public async Task Get_allDeviceTypesGranted_reflects_the_granted_scope_not_the_requested_set()
    {
        await SeedInstanceAndReleaseAsync(
            requested: new[] { PluginPermissions.DevicesRead }, deviceTypes: new[] { "Climate", "Lock" });
        db.PluginGrants.Add(new PluginGrant(repoId, TypeId,
            new[] { PluginPermissions.DevicesRead }, new[] { "Climate" }, Array.Empty<string>(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var resp = await Sut().GetPermissionsAsync(actor, TypeId);

        resp.AllDeviceTypesGranted.Should().BeFalse("a narrowed device-type subset is not 'all types'");
        resp.DeviceTypesGranted.Should().BeEquivalentTo(new[] { "Climate" });
        resp.DeviceTypesRequested.Should().BeEquivalentTo(new[] { "Climate", "Lock" });
    }

    [Fact]
    public async Task Get_empty_granted_of_a_specific_request_is_deny_all_not_all_types()
    {
        await SeedInstanceAndReleaseAsync(
            requested: new[] { PluginPermissions.DevicesRead }, deviceTypes: new[] { "Climate", "Lock" });
        db.PluginGrants.Add(new PluginGrant(repoId, TypeId,
            new[] { PluginPermissions.DevicesRead }, Array.Empty<string>(), Array.Empty<string>(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var resp = await Sut().GetPermissionsAsync(actor, TypeId);

        resp.AllDeviceTypesGranted.Should().BeFalse("empty granted of a SPECIFIC request is deny-all, NOT all types");
        resp.DeviceTypesGranted.Should().BeEmpty();
    }

    [Fact]
    public async Task Get_a_stored_device_type_list_that_names_no_known_type_of_an_all_types_plugin_is_deny_all_not_all_types()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead });
        db.PluginGrants.Add(new PluginGrant(repoId, TypeId,
            new[] { PluginPermissions.DevicesRead }, new[] { "not-a-device-type" }, Array.Empty<string>(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var resp = await Sut().GetPermissionsAsync(actor, TypeId);

        resp.AllDeviceTypesGranted.Should().BeFalse();
        resp.DeviceTypesGranted.Should().BeEmpty();
    }

    [Fact]
    public async Task Get_all_types_plugin_narrowed_to_a_subset_is_not_all_types()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead });
        db.PluginGrants.Add(new PluginGrant(repoId, TypeId,
            new[] { PluginPermissions.DevicesRead }, new[] { "Climate" }, Array.Empty<string>(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var resp = await Sut().GetPermissionsAsync(actor, TypeId);

        resp.AllDeviceTypesGranted.Should().BeFalse("an all-types plugin narrowed to a subset is no longer 'all types'");
        resp.DeviceTypesGranted.Should().BeEquivalentTo(new[] { "Climate" });
    }

    [Fact]
    public async Task Update_device_type_beyond_requested_is_rejected()
    {
        await SeedInstanceAndReleaseAsync(
            requested: new[] { PluginPermissions.DevicesRead }, deviceTypes: new[] { "Climate" });
        var act = () => Sut().UpdatePermissionsAsync(actor, TypeId,
            new UpdatePluginPermissionsRequest(
                GrantedCodes: new[] { PluginPermissions.DevicesRead },
                GrantedDeviceTypes: new[] { "Climate", "Lock" }, GrantedHosts: null!));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Lock*");
    }

    [Fact]
    public async Task Update_host_beyond_requested_is_rejected_400()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead }, hosts: new[] { "api.spotify.com" });
        var act = () => Sut().UpdatePermissionsAsync(actor, TypeId, new UpdatePluginPermissionsRequest(
            GrantedCodes: new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound },
            GrantedDeviceTypes: Array.Empty<string>(),
            GrantedHosts: new[] { "api.spotify.com", "evil.example.com" }));
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*evil.example.com*");
    }

    [Fact]
    public async Task Update_persists_a_within_requested_host_subset()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead },
            hosts: new[] { "api.spotify.com", "accounts.spotify.com" });
        var result = await Sut().UpdatePermissionsAsync(actor, TypeId, new UpdatePluginPermissionsRequest(
            GrantedCodes: new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound },
            GrantedDeviceTypes: Array.Empty<string>(), GrantedHosts: new[] { "api.spotify.com" }));
        result.HostsGranted.Should().BeEquivalentTo(new[] { "api.spotify.com" });
        result.AllHostsGranted.Should().BeFalse();
        (await db.PluginGrants.FirstAsync(g => g.RepositoryId == repoId && g.PluginTypeId == TypeId))
            .GrantedHosts().Should().BeEquivalentTo(new[] { "api.spotify.com" });
    }

    [Fact]
    public async Task Get_reports_requested_and_granted_hosts_deny_by_default()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead },
            hosts: new[] { "api.spotify.com", "*.spotify.com" });
        db.PluginGrants.Add(new PluginGrant(repoId, TypeId,
            new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound },
            Array.Empty<string>(), new[] { "api.spotify.com" }, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var resp = await Sut().GetPermissionsAsync(actor, TypeId);
        resp.HostsRequested.Should().BeEquivalentTo(new[] { "api.spotify.com", "*.spotify.com" });
        resp.HostsGranted.Should().BeEquivalentTo(new[] { "api.spotify.com" });
        resp.AllHostsGranted.Should().BeFalse();
    }

    [Fact]
    public async Task Get_empty_granted_hosts_is_deny_all_not_any()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead }, hosts: new[] { "api.spotify.com" });
        db.PluginGrants.Add(new PluginGrant(repoId, TypeId,
            new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound },
            Array.Empty<string>(), Array.Empty<string>(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var resp = await Sut().GetPermissionsAsync(actor, TypeId);
        resp.HostsGranted.Should().BeEmpty();
        resp.AllHostsGranted.Should().BeFalse("empty granted hosts is deny-all, NOT any-host");
    }

    [Fact]
    public async Task Get_star_grant_is_all_hosts_granted()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead }, hosts: new[] { "*" });
        db.PluginGrants.Add(new PluginGrant(repoId, TypeId,
            new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound },
            Array.Empty<string>(), new[] { "*" }, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var resp = await Sut().GetPermissionsAsync(actor, TypeId);
        resp.AllHostsGranted.Should().BeTrue();
        resp.HostsGranted.Should().BeEmpty("the \"*\" sentinel is excluded from the raw Tokens list");
    }

    [Fact]
    public async Task Update_star_requested_and_granted_persists_star_and_GET_reports_AllHostsGranted()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead }, hosts: new[] { "*" });

        var putResult = await Sut().UpdatePermissionsAsync(actor, TypeId, new UpdatePluginPermissionsRequest(
            GrantedCodes: new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound },
            GrantedDeviceTypes: Array.Empty<string>(),
            GrantedHosts: new[] { "*" }));

        putResult.AllHostsGranted.Should().BeTrue("PUT [\"*\"] on a [\"*\"]-requested plugin must grant any host");
        putResult.HostsGranted.Should().BeEmpty("the sentinel is excluded from raw Tokens");

        var getResult = await Sut().GetPermissionsAsync(actor, TypeId);
        getResult.AllHostsGranted.Should().BeTrue("persisted grant must survive a round-trip through GET");

        var grant = await db.PluginGrants.FirstAsync(g => g.RepositoryId == repoId && g.PluginTypeId == TypeId);
        grant.GrantedHosts().Should().BeEquivalentTo(new[] { PluginHostScope.AnyHostToken },
            "the \"*\" sentinel must be stored so the runtime admits any host");
    }

    [Fact]
    public async Task A_type_the_pinned_state_records_as_uninstalled_is_not_found_on_GET_or_PUT()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead });
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(TypeId);
        registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { [TypeId] = factory }, new DiscoveryMatcherIndex([]));
        stateView.TryGet().Returns(new PluginTypeState(new Dictionary<string, PluginTypeEntry>(StringComparer.Ordinal)
        {
            [PluginTypeState.Fold(TypeId)] = new PluginTypeEntry(TypeId, null, null, null, DateTimeOffset.UnixEpoch),
        }.ToFrozenDictionary(StringComparer.Ordinal)));

        var get = () => Sut().GetPermissionsAsync(actor, TypeId);
        await get.Should().ThrowAsync<PluginTypeNotFoundException>("the pinned state says uninstalled");

        var put = () => Sut().UpdatePermissionsAsync(actor, TypeId, new UpdatePluginPermissionsRequest(
            GrantedCodes: new[] { PluginPermissions.DevicesRead },
            GrantedDeviceTypes: Array.Empty<string>(),
            GrantedHosts: Array.Empty<string>()));
        await put.Should().ThrowAsync<PluginTypeNotFoundException>("no grant is written for an uninstalled type");
        (await db.PluginGrants.CountAsync(g => g.PluginTypeId == TypeId)).Should().Be(0);
    }

    [Fact]
    public async Task Update_host_grant_is_case_insensitive_vs_requested()
    {
        await SeedInstanceAndReleaseAsync(requested: new[] { PluginPermissions.DevicesRead },
            hosts: new[] { "api.spotify.com" });

        var act = () => Sut().UpdatePermissionsAsync(actor, TypeId, new UpdatePluginPermissionsRequest(
            GrantedCodes: new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound },
            GrantedDeviceTypes: Array.Empty<string>(),
            GrantedHosts: new[] { "API.Spotify.com" }));

        await act.Should().NotThrowAsync("host matching is case-insensitive per DNS semantics");
    }
}
