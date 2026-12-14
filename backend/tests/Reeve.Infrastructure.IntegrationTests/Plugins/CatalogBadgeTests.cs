using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class CatalogBadgeTests
{
    private static readonly string KeyAlpha = Convert.ToBase64String(Enumerable.Repeat((byte)0, 1952).ToArray());
    private static readonly string KeyBeta = Convert.ToBase64String(Enumerable.Repeat((byte)2, 1952).ToArray());
    private static readonly string KeyGamma = Convert.ToBase64String(Enumerable.Repeat((byte)3, 1952).ToArray());

    private static readonly string KeyAlphaLowered = KeyAlpha.ToLowerInvariant();

    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager pim = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginAssemblyChangeStore changeStore = Substitute.For<IPluginAssemblyChangeStore>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly Guid actor = Guid.NewGuid();

    public CatalogBadgeTests()
    {
        clock.UtcNow.Returns(new DateTimeOffset(2026, 5, 22, 0, 0, 0, TimeSpan.Zero));
        pim.GetHealth(Arg.Any<Guid>())
            .Returns(new PluginHealthReport(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow));
        pim.GetHealthSnapshot(Arg.Any<Guid>())
            .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, null, null, 0, null, null, null));
    }

    [Fact]
    public async Task DTO_emits_bool_verified()
    {
        var f = StubFactory("badge.dto");
        var (svc, _) = NewService(nameof(DTO_emits_bool_verified), f);

        var dto = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.dto");

        dto.Verified.Should().BeFalse();
    }

    [Fact]
    public async Task Unsigned_plugin_is_not_verified_even_when_trusted_set_is_populated()
    {
        var f = StubFactory("badge.row-a");
        var (svc, db) = NewService(nameof(Unsigned_plugin_is_not_verified_even_when_trusted_set_is_populated),
            f, trusted: new[] { KeyAlpha });
        AddInstalled(db, "badge.row-a", SignatureStatus.Unsigned, verifyingKey: null);
        await db.SaveAllAsync();

        var dto = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.row-a");
        dto.Verified.Should().BeFalse();
    }

    [Fact]
    public async Task Failed_verification_is_not_verified()
    {
        var f = StubFactory("badge.failed");
        var (svc, db) = NewService(nameof(Failed_verification_is_not_verified),
            f, trusted: new[] { KeyAlpha });
        AddInstalled(db, "badge.failed", SignatureStatus.VerificationFailed, verifyingKey: null);
        await db.SaveAllAsync();

        var dto = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.failed");
        dto.Verified.Should().BeFalse();
    }

    [Fact]
    public async Task Signed_by_non_project_key_is_not_verified()
    {
        var f = StubFactory("badge.row-b");
        var (svc, db) = NewService(nameof(Signed_by_non_project_key_is_not_verified),
            f, trusted: new[] { KeyAlpha });
        AddInstalled(db, "badge.row-b", SignatureStatus.Verified, KeyGamma);
        await db.SaveAllAsync();

        var dto = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.row-b");
        dto.Verified.Should().BeFalse();
    }

    [Fact]
    public async Task Signed_by_project_key_in_trusted_set_is_verified()
    {
        var f = StubFactory("badge.row-c");
        var (svc, db) = NewService(nameof(Signed_by_project_key_in_trusted_set_is_verified),
            f, trusted: new[] { KeyAlpha });
        AddInstalled(db, "badge.row-c", SignatureStatus.Verified, KeyAlpha);
        await db.SaveAllAsync();

        var dto = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.row-c");
        dto.Verified.Should().BeTrue();
    }

    [Fact]
    public async Task Multiple_trusted_keys_any_match_verifies()
    {
        var f = StubFactory("badge.multi-key");
        var (svc, db) = NewService(nameof(Multiple_trusted_keys_any_match_verifies),
            f, trusted: new[] { KeyAlpha, KeyBeta, KeyGamma });
        AddInstalled(db, "badge.multi-key", SignatureStatus.Verified, KeyBeta);
        await db.SaveAllAsync();

        var dto = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.multi-key");
        dto.Verified.Should().BeTrue();
    }

    [Fact]
    public async Task Base64_comparison_is_case_sensitive_lowercase_key_does_not_match()
    {
        var f = StubFactory("badge.case");
        var (svc, db) = NewService(nameof(Base64_comparison_is_case_sensitive_lowercase_key_does_not_match),
            f, trusted: new[] { KeyAlpha });
        AddInstalled(db, "badge.case", SignatureStatus.Verified, KeyAlphaLowered);
        await db.SaveAllAsync();

        var dto = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.case");
        dto.Verified.Should().BeFalse(
            because: "base64 strings are case-sensitive — lowercase derivative must not be treated as the same trusted key");
    }

    [Fact]
    public async Task Trusted_key_with_leading_trailing_whitespace_in_config_is_trimmed()
    {
        var f = StubFactory("badge.trim");
        var (svc, db) = NewService(nameof(Trusted_key_with_leading_trailing_whitespace_in_config_is_trimmed),
            f, trusted: new[] { "  " + KeyAlpha + "\t  " });
        AddInstalled(db, "badge.trim", SignatureStatus.Verified, KeyAlpha);
        await db.SaveAllAsync();

        var dto = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.trim");
        dto.Verified.Should().BeTrue();
    }

    [Fact]
    public async Task Runtime_rotation_removes_verified_status_on_next_query()
    {
        var f = StubFactory("badge.rotate");
        var monitor = new MutableMonitor(new PluginsOptions { VerifiedPublicKeys = new[] { KeyAlpha } });
        var (svc, db) = NewService(nameof(Runtime_rotation_removes_verified_status_on_next_query), f, monitor);
        AddInstalled(db, "badge.rotate", SignatureStatus.Verified, KeyAlpha);
        await db.SaveAllAsync();

        var first = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.rotate");
        first.Verified.Should().BeTrue();

        monitor.Set(new PluginsOptions { VerifiedPublicKeys = Array.Empty<string>() });

        var second = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.rotate");
        second.Verified.Should().BeFalse(
            because: "a VerifiedPublicKeys change must take effect on the next catalog fetch with no host restart");
    }

    [Fact]
    public async Task Runtime_rotation_adds_verified_status_when_key_added()
    {
        var f = StubFactory("badge.rotate-add");
        var monitor = new MutableMonitor(new PluginsOptions { VerifiedPublicKeys = Array.Empty<string>() });
        var (svc, db) = NewService(nameof(Runtime_rotation_adds_verified_status_when_key_added), f, monitor);
        AddInstalled(db, "badge.rotate-add", SignatureStatus.Verified, KeyAlpha);
        await db.SaveAllAsync();

        var first = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.rotate-add");
        first.Verified.Should().BeFalse();

        monitor.Set(new PluginsOptions { VerifiedPublicKeys = new[] { KeyAlpha } });

        var second = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.rotate-add");
        second.Verified.Should().BeTrue();
    }

    [Fact]
    public async Task The_newest_record_decides_the_badge_not_a_stale_rival()
    {
        var f = StubFactory("badge.rival-rows");
        var (svc, db) = NewService(nameof(The_newest_record_decides_the_badge_not_a_stale_rival),
            f, trusted: new[] { KeyAlpha });
        AddInstalled(db, "badge.rival-rows", SignatureStatus.Verified, KeyAlpha, clock.UtcNow);
        AddInstalled(db, "badge.rival-rows", SignatureStatus.Unsigned, null, clock.UtcNow.AddDays(1));
        await db.SaveAllAsync();

        var dto = (await svc.GetPluginTypesAsync(actor, CancellationToken.None))
            .Single(t => t.PluginTypeId == "badge.rival-rows");
        dto.Verified.Should().BeFalse(
            because: "the newest install is unsigned, and a stale verified row must not vouch for it");
    }

    private (PluginManagementService Service, Infrastructure.Persistence.ReeveDbContext Db) NewService(
        string testName, IPluginFactory factory, string[]? trusted = null)
        => NewService(testName, factory, new MutableMonitor(new PluginsOptions
        {
            VerifiedPublicKeys = trusted ?? Array.Empty<string>(),
        }));

    private (PluginManagementService Service, Infrastructure.Persistence.ReeveDbContext Db) NewService(
        string testName, IPluginFactory factory, IOptionsMonitor<PluginsOptions> monitor)
    {
        var db = TestDbContextFactory.Create(testName);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { [factory.PluginTypeId] = factory },
            new DiscoveryMatcherIndex([]));
        var settings = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            db,
            TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        var svc = new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(), registry,
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]), pim, changeStore, audit, settings, authz, clock, monitor, Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Reeve.Workloads.Testing.HostModuleStore.InstanceRepository(db),
            Reeve.Workloads.Testing.HostModuleStore.Context(db),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(pim),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: TestPluginFlows.InProcess(pim),
            poolHostRefusals: FixedPoolHostRefusals.Never());
        return (svc, db);
    }

    private void AddInstalled(
        Infrastructure.Persistence.ReeveDbContext db,
        string pluginTypeId,
        SignatureStatus status,
        string? verifyingKey,
        DateTimeOffset? stamp = null)
    {
        var at = stamp ?? clock.UtcNow;
        var installation = new PluginInstallation(Guid.NewGuid(), pluginTypeId, "1.0.0", Guid.NewGuid(), at);
        installation.SetSignature(status, verifyingKey);
        db.PluginInstallations.Add(installation);
    }

    private static IPluginFactory StubFactory(string id)
    {
        var f = Substitute.For<IPluginFactory>();
        f.PluginTypeId.Returns(id);
        f.DisplayName.Returns(id);
        f.Description.Returns("Verified-badge stub.");
        f.Category.Returns(PluginCategory.Input);
        f.ConfigurationSchema.Returns(Array.Empty<PluginConfigField>());
        return f;
    }

    private sealed class MutableMonitor : IOptionsMonitor<PluginsOptions>
    {
        private PluginsOptions current;
        public MutableMonitor(PluginsOptions value) { current = value; }
        public PluginsOptions CurrentValue => current;
        public PluginsOptions Get(string? name) => current;
        public IDisposable? OnChange(Action<PluginsOptions, string?> listener) => null;
        public void Set(PluginsOptions next) { current = next; }
    }
}
