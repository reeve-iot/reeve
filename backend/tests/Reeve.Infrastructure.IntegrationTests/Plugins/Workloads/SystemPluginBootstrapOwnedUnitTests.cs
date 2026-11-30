using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class SystemPluginBootstrapOwnedUnitTests
{
    private const string SystemPluginTypeId = "discovery-host";
    private const string WorkloadId = "discovery";

    private const string SeededInstanceTypeId = "system";

    private static readonly DateTimeOffset Now = new(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

    private static string NonPrivilegedDeploymentJson(string workloadId = WorkloadId) => $$"""
    {
      "schemaVersion": 1,
      "workloads": [
        {
          "id": "{{workloadId}}",
          "displayName": "Discovery host",
          "image": {
            "ref": "registry.example.com/reeve/discovery-host",
            "digest": "sha256:1111111111111111111111111111111111111111111111111111111111111111",
            "platforms": ["linux/amd64"]
          },
          "kind": "single-node",
          "health": { "mode": "container" },
          "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
        }
      ]
    }
    """;

    private static string PrivilegedDeploymentJson() => $$"""
    {
      "schemaVersion": 1,
      "workloads": [
        {
          "id": "{{WorkloadId}}",
          "displayName": "Discovery host",
          "image": {
            "ref": "registry.example.com/reeve/discovery-host",
            "digest": "sha256:2222222222222222222222222222222222222222222222222222222222222222",
            "platforms": ["linux/amd64"]
          },
          "kind": "single-node",
          "network": { "hostNetwork": true },
          "privileges": { "privileged": true, "runAsRoot": true },
          "health": { "mode": "container" },
          "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
        }
      ]
    }
    """;

    [Fact]
    public async Task First_boot_creates_exactly_one_grant_one_enabled_instance_and_materializes()
    {
        using var h = new Harness(new FakeSystemFactory(SystemPluginTypeId, NonPrivilegedDeploymentJson()));

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);
        h.Db.ChangeTracker.Clear();

        var grants = await h.Db.PluginGrants.ToListAsync();
        grants.Should().ContainSingle("a system plugin gets exactly one bundled grant");
        grants[0].RepositoryId.Should().Be(PluginGrant.BundledRepositoryId, "the grant is bundled/first-party");
        grants[0].PluginTypeId.Should().Be(SystemPluginTypeId);
        (await h.Consent.GetProfileAsync(grants[0].RepositoryId, grants[0].PluginTypeId, CancellationToken.None))
            .Should().NotBeNull("owner-implicit consent is auto-granted (no interactive install)");

        var instances = await h.Instances.ToListAsync();
        instances.Should().ContainSingle("a system plugin gets exactly one instance");
        instances[0].PluginTypeId.Should().Be(SystemPluginTypeId);
        instances[0].IsEnabled.Should().BeTrue("a system plugin is auto-ENABLED on first appearance");

        h.Materialized.Should().ContainSingle().Which.Should().Be(instances[0].Id);
    }

    [Fact]
    public async Task The_owner_implicit_profile_is_recorded_onto_an_existing_grant_and_names_no_attachments()
    {
        using var h = new Harness(new FakeSystemFactory(SystemPluginTypeId, NonPrivilegedDeploymentJson()));
        var stale = new PluginGrant(
            PluginGrant.BundledRepositoryId, SystemPluginTypeId, [DeploymentGrantPrecedence.DeployCode], [], [], Now.AddDays(-1));
        h.Db.PluginGrants.Add(stale);
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);
        h.Db.ChangeTracker.Clear();

        var profile = await h.Consent.GetProfileAsync(PluginGrant.BundledRepositoryId, SystemPluginTypeId, CancellationToken.None);
        profile!.Workloads.Should().ContainKey(WorkloadId, "the owner-implicit profile was recorded");
        profile.AttachmentNames.GetValueOrDefault(WorkloadId).Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_materialize_row_conflict_retries_the_consent_judgement()
    {
        using var h = new Harness(new FakeSystemFactory(SystemPluginTypeId, NonPrivilegedDeploymentJson()))
        {
            MaterializeConflicts = 1,
        };

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);

        var instanceId = (await h.Instances.SingleAsync()).Id;
        h.Materialized.Should().HaveCount(2).And.OnlyContain(id => id == instanceId);
    }

    [Fact]
    public async Task Owner_implicit_consent_profile_captures_the_privileged_flags()
    {
        using var h = new Harness(new FakeSystemFactory(SystemPluginTypeId, PrivilegedDeploymentJson()));

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);
        h.Db.ChangeTracker.Clear();

        var grant = await h.Db.PluginGrants.SingleAsync();
        var recorded = await h.Consent.GetProfileAsync(
            grant.RepositoryId, grant.PluginTypeId, CancellationToken.None);
        recorded.Should().NotBeNull();
        var workloadProfile = recorded!.Workloads[WorkloadId];
        workloadProfile.Privileged.Should().BeTrue("the consent profile must record the real privileged flag (not hide it)");
        workloadProfile.RunAsRoot.Should().BeTrue("owner-implicit consent still captures runAsRoot for UI transparency");
        workloadProfile.HostNetwork.Should().BeTrue("hostNetwork is a security-axis flag the profile must capture");
    }

    [Fact]
    public async Task A_system_factory_that_requests_no_deploy_permission_gets_no_owner_implicit_consent()
    {
        using var h = new Harness(new FakeSystemFactory(
            SystemPluginTypeId, PrivilegedDeploymentJson(), requestsDeployPermission: false));

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);
        h.Db.ChangeTracker.Clear();

        var grant = await h.Db.PluginGrants.SingleAsync();
        DeploymentGrantPrecedence.PermitsDeployment(grant).Should().BeFalse(
            "precondition: the factory asked for nothing, so the minted grant permits no deployment.");
        (await h.Consent.GetProfileAsync(grant.RepositoryId, grant.PluginTypeId, CancellationToken.None))
            .Should().BeNull("consent recorded on a grant that permits nothing is consent nobody can read.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_existing_bundled_grant_is_only_seeded_with_consent_while_it_permits_deployment(
        bool permitsDeployment)
    {
        using var h = new Harness(new FakeSystemFactory(SystemPluginTypeId, PrivilegedDeploymentJson()));
        h.Db.PluginGrants.Add(new PluginGrant(
            PluginGrant.BundledRepositoryId,
            SystemPluginTypeId,
            grantedCodes: permitsDeployment ? new[] { DeploymentGrantPrecedence.DeployCode } : [],
            grantedDeviceTypes: Array.Empty<string>(),
            grantedHosts: Array.Empty<string>(),
            createdAtUtc: Now));
        await h.Db.SaveChangesAsync();

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);
        h.Db.ChangeTracker.Clear();

        (await h.Db.PluginGrants.CountAsync()).Should().Be(1,
            "the seed resolves the bundled row by exact identity, so it must never mint a second one");
        var grant = await h.Db.PluginGrants.SingleAsync();
        var recorded = await h.Consent.GetProfileAsync(
            grant.RepositoryId, grant.PluginTypeId, CancellationToken.None);

        if (permitsDeployment)
        {
            recorded.Should().NotBeNull(
                "the positive control: the same row, with the code, is seeded so its workloads can be materialized.");
            return;
        }

        recorded.Should().BeNull(
            "a revoked grant is consent-ABSENT, and a boot that re-seeds it re-approves what an operator removed.");
    }

    [Fact]
    public async Task Re_run_is_idempotent_and_creates_no_duplicate_grant_or_instance()
    {
        using var h = new Harness(new FakeSystemFactory(SystemPluginTypeId, NonPrivilegedDeploymentJson()));

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);
        h.Db.ChangeTracker.Clear();
        var firstInstanceId = (await h.Instances.SingleAsync()).Id;
        var firstGrantId = (await h.Db.PluginGrants.SingleAsync()).Id;

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);
        h.Db.ChangeTracker.Clear();

        (await h.Db.PluginGrants.CountAsync()).Should().Be(1, "the bundled grant is keyed by (BundledRepositoryId, type) — no duplicate");
        (await h.Instances.CountAsync()).Should().Be(1, "the instance is keyed by plugin type — no duplicate");
        (await h.Instances.SingleAsync()).Id.Should().Be(firstInstanceId, "the same deterministic instance id is reused");
        (await h.Db.PluginGrants.SingleAsync()).Id.Should().Be(firstGrantId);
    }

    [Fact]
    public async Task A_non_system_factory_is_ignored_by_the_hook()
    {
        using var h = new Harness(new FakeNonSystemFactory("virtual-devices", NonPrivilegedDeploymentJson()));

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);
        h.Db.ChangeTracker.Clear();

        (await h.Db.PluginGrants.CountAsync()).Should().Be(0, "a non-system factory contributes no auto-grant");
        (await h.Instances.CountAsync()).Should().Be(0, "a non-system factory is not auto-created");
        h.Materialized.Should().BeEmpty();
    }

    [Fact]
    public async Task An_operator_disabled_system_plugin_is_not_re_enabled_on_re_run()
    {
        using var h = new Harness(new FakeSystemFactory(SystemPluginTypeId, NonPrivilegedDeploymentJson()));

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);
        h.Db.ChangeTracker.Clear();
        var instance = await h.Db.PluginInstances.SingleAsync(i => i.PluginTypeId == SystemPluginTypeId);
        instance.IsEnabled.Should().BeTrue();

        instance.SetEnabled(false, Now.AddHours(1));
        await h.Db.SaveChangesAsync();
        h.Materialized.Clear();

        await h.Unit.EnsureSystemPluginsAsync(CancellationToken.None);
        h.Db.ChangeTracker.Clear();

        (await h.Instances.SingleAsync()).IsEnabled.Should().BeFalse("the boot hook must respect an explicit operator disable");
        h.Materialized.Should().BeEmpty("a disabled system plugin is not re-materialized on re-run");
    }

    [Fact]
    public async Task A_run_whose_materialization_failed_lets_the_failure_out_and_the_next_run_completes_it()
    {
        using var h = new Harness(new FakeSystemFactory(SystemPluginTypeId, NonPrivilegedDeploymentJson()))
        {
            MaterializeFailures = 1,
        };

        var first = () => h.Unit.RunAsync(new Reeve.Tests.Shared.TestOwnedContext(), CancellationToken.None);
        await first.Should().ThrowAsync<AggregateException>();
        await h.Unit.RunAsync(new Reeve.Tests.Shared.TestOwnedContext(), CancellationToken.None);

        var instanceId = (await h.Instances.SingleAsync()).Id;
        h.Materialized.Should().HaveCount(2).And.OnlyContain(id => id == instanceId);
    }

    private sealed class Harness : IDisposable
    {
        private readonly string databaseName = Guid.NewGuid().ToString("n");

        public ReeveDbContext Db { get; }

        public IQueryable<PluginInstance> Instances => InstancesBeyondTheSeed(Db);

        public IDeploymentConsentStore Consent
            => Reeve.Workloads.Testing.HostModuleStore.ConsentStore(Db);
        public IWorkloadConsentEnforcer Enforcer { get; } = Substitute.For<IWorkloadConsentEnforcer>();
        public List<Guid> Materialized { get; } = new();
        public int MaterializeConflicts { get; set; }
        public int MaterializeFailures { get; set; }
        public SystemPluginBootstrapOwnedUnit Unit { get; }

        public Harness(IPluginFactory factory)
        {
            Db = TestDbContextFactory.Create(databaseName);

            Enforcer.MaterializeAsync(
                    Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    Materialized.Add(ci.ArgAt<Guid>(0));
                    if (MaterializeConflicts > 0)
                    {
                        MaterializeConflicts--;
                        throw new WorkloadConcurrencyConflictException("lost row race") { EntityId = Guid.NewGuid() };
                    }

                    if (MaterializeFailures > 0)
                    {
                        MaterializeFailures--;
                        throw new InvalidOperationException("provider unavailable");
                    }

                    return new WorkloadConsentMaterializeResult(WorkloadConsentMaterializeOutcome.Materialized);
                });

            var registry = new PluginRegistry(
                new Dictionary<string, IPluginFactory> { [factory.PluginTypeId] = factory },
                new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

            Unit = new SystemPluginBootstrapOwnedUnit(
                registry,
                new SingleContextScopeFactory(Db, Enforcer),
                new FixedClock(Now),
                NullLogger<SystemPluginBootstrapOwnedUnit>.Instance);
        }

        public void Dispose() => Db.Dispose();

        private static IQueryable<PluginInstance> InstancesBeyondTheSeed(ReeveDbContext db)
            => db.PluginInstances.AsNoTracking().Where(i => i.PluginTypeId != SeededInstanceTypeId);
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }

    private sealed class SingleContextScopeFactory(
        ReeveDbContext db, IWorkloadConsentEnforcer enforcer)
        : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        public IServiceScope CreateScope() => this;
        public IServiceProvider ServiceProvider => this;
        public void Dispose() { }

        public object? GetService(Type serviceType)
            => serviceType == typeof(ReeveDbContext) ? db
             : serviceType == typeof(IWorkloadConsentEnforcer) ? enforcer
             : serviceType == typeof(IDeploymentConsentStore)
                 ? Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db)
             : null;
    }

    private class FakeNonSystemFactory(string pluginTypeId, string? deploymentJson) : IPluginFactory
    {
        public string PluginTypeId { get; } = pluginTypeId;
        public string DisplayName => PluginTypeId;
        public string Description => "test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public string? DeploymentManifestJson { get; } = deploymentJson;

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => throw new NotSupportedException("not started in these tests");
    }

    private sealed class FakeSystemFactory(
        string pluginTypeId, string? deploymentJson, bool requestsDeployPermission = true)
        : FakeNonSystemFactory(pluginTypeId, deploymentJson), IPluginFactory
    {
        public bool IsSystem => true;

        public IReadOnlyList<string> RequestedPermissions { get; } =
            requestsDeployPermission ? [DeploymentGrantPrecedence.DeployCode] : [];
    }
}
