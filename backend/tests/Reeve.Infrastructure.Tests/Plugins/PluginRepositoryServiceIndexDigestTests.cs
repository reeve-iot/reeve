using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceIndexDigestTests : IDisposable
{
    private const string OciHost = "registry.example";
    private const string Slug = $"{OciHost}/reeve/reeve-plugin-matter";
    private const string Tag = "1.0.0";
    private const string NamedDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherDigest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static readonly DateTimeOffset Now = new(2026, 7, 21, 19, 7, 4, TimeSpan.Zero);

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly ILogger<PluginRepositoryService> logger = NullLogger<PluginRepositoryService>.Instance;
    private readonly RejectedOciTagMemo memo = new();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid indexId = Guid.NewGuid();

    private const string ValidManifest = """
    {
      "pluginTypeId": "matter",
      "version": "1.0.0",
      "displayName": "Matter",
      "dllAssetName": "Matter.dll",
      "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
    }
    """;

    public PluginRepositoryServiceIndexDigestTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        db.ResourceIndexes.Add(new ResourceIndex(indexId, "Official", "https://index.example/index.json", "main",
            priority: 100, credentialId: null, createdByUserId: actorId, createdAtUtc: DateTimeOffset.UnixEpoch));
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, "plugin", "matter", "oci", null,
            $"{Slug}:{Tag}", Tag, NamedDigest, yanked: false, reason: null, fetchedAtUtc: DateTimeOffset.UnixEpoch));
        db.SaveChanges();

        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { Tag });
    }

    public void Dispose() => db.Dispose();

    private void AddRepository(Guid? ownerIndexId)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, Slug, "Matter", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch,
            credentialId: null, ownerIndexId: ownerIndexId));
        db.SaveChanges();
    }

    private void RegistryServes(string manifestDigest, string tag = Tag)
        => ociClient.GetPluginDescriptorAsync($"{Slug}:{tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new OciPluginDescriptor(Encoding.UTF8.GetBytes(ValidManifest.Replace(Tag, tag, StringComparison.Ordinal)), "application/json",
                "sha256:1111111111111111111111111111111111111111111111111111111111111111",
                "application/vnd.reeve.plugin.layer.v1.tar", manifestDigest));

    private void RegistryServesTheListedManifestAt(string tag, string manifestDigest)
        => ociClient.GetPluginDescriptorAsync($"{Slug}:{tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new OciPluginDescriptor(Encoding.UTF8.GetBytes(ValidManifest), "application/json",
                "sha256:1111111111111111111111111111111111111111111111111111111111111111",
                "application/vnd.reeve.plugin.layer.v1.tar", manifestDigest));

    private void IndexListsVersion(string version)
    {
        db.ResourceIndexEntries.RemoveRange(db.ResourceIndexEntries);
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, "plugin", "matter", "oci", null,
            $"{Slug}:{Tag}", version, NamedDigest, yanked: false, reason: null, fetchedAtUtc: DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private Task SyncAsync() => CreateService().SyncInternalAsync(repoId, actorId, CancellationToken.None);

    private Task<bool> ReleaseRecordedAsync(string version = Tag)
        => db.PluginRepositoryReleases.AnyAsync(r => r.RepositoryId == repoId && r.Version == version);

    private void ExistingRelease(string version)
    {
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, ValidManifest.Replace(Tag, version, StringComparison.Ordinal),
            $"{Slug}:{version}", "1111111111111111111111111111111111111111111111111111111111111111", isYanked: false,
            DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    [Fact]
    public async Task An_index_yank_marks_the_recorded_release_even_when_the_registry_walk_fails()
    {
        AddRepository(indexId);
        ExistingRelease(Tag);
        db.ResourceIndexEntries.RemoveRange(db.ResourceIndexEntries);
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, "plugin", "matter", "oci", null,
            $"{Slug}:{Tag}", Tag, NamedDigest, yanked: true, reason: null, fetchedAtUtc: DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<string>>(_ => throw new InvalidOperationException("registry repository is gone"));

        var act = () => SyncAsync();

        await act.Should().ThrowAsync<InvalidOperationException>();
        var release = await db.PluginRepositoryReleases.AsNoTracking().SingleAsync(r => r.RepositoryId == repoId);
        release.IsYanked.Should().BeTrue();
        release.YankedByIndexId.Should().Be(indexId);
    }

    [Fact]
    public async Task A_release_recorded_earlier_is_withdrawn_when_the_registry_now_serves_a_manifest_the_index_does_not_name()
    {
        AddRepository(indexId);
        ExistingRelease(Tag);
        RegistryServes(OtherDigest);

        await SyncAsync();

        (await ReleaseRecordedAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("nightly")]
    [InlineData("2026.11.20.1")]
    [InlineData("1.0.0+build")]
    public async Task A_listed_version_no_tag_can_carry_is_a_sync_error_that_offers_nothing_and_keeps_recorded_releases(string listed)
    {
        IndexListsVersion(listed);
        AddRepository(indexId);
        ExistingRelease("0.9.0");
        RegistryServes(NamedDigest);

        await SyncAsync();

        (await ReleaseRecordedAsync()).Should().BeFalse();
        (await ReleaseRecordedAsync("0.9.0")).Should().BeTrue();
        (await db.PluginRepositories.SingleAsync(r => r.Id == repoId)).LastSyncError.Should().Contain(listed);
        await ociClient.DidNotReceive().GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_digest_mismatch_leaves_the_repository_in_sync_error()
    {
        AddRepository(indexId);
        RegistryServes(OtherDigest);

        await SyncAsync();

        (await db.PluginRepositories.SingleAsync(r => r.Id == repoId)).LastSyncError.Should().NotBeNull();
    }

    [Fact]
    public async Task An_index_owned_repository_does_not_offer_a_version_newer_than_the_one_its_index_lists()
    {
        AddRepository(indexId);
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { "99.0.0", Tag });
        RegistryServes(OtherDigest, "99.0.0");
        RegistryServes(NamedDigest);

        await SyncAsync();

        (await ReleaseRecordedAsync("99.0.0")).Should().BeFalse();
        (await ReleaseRecordedAsync()).Should().BeTrue();
        (await db.PluginRepositories.SingleAsync(r => r.Id == repoId)).LastSyncError.Should().BeNull(
            "a version the index has not listed yet is the ordinary lag of an index build, not a contradiction");
    }

    [Fact]
    public async Task A_version_newer_than_the_index_lists_that_was_recorded_earlier_is_withdrawn()
    {
        AddRepository(indexId);
        ExistingRelease("99.0.0");
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { "99.0.0", Tag });
        RegistryServes(NamedDigest);

        await SyncAsync();

        (await ReleaseRecordedAsync("99.0.0")).Should().BeFalse();
    }

    [Theory]
    [InlineData("1.0.00")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0-")]
    [InlineData("1.0")]
    [InlineData("1.0.0+build")]
    public async Task An_alias_tag_of_the_listed_version_is_not_offered(string alias)
    {
        AddRepository(indexId);
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { alias, Tag });
        RegistryServes(NamedDigest);
        RegistryServesTheListedManifestAt(alias, OtherDigest);

        await SyncAsync();

        (await ReleaseRecordedAsync(alias)).Should().BeFalse();
        (await ReleaseRecordedAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task An_alias_release_recorded_earlier_is_withdrawn()
    {
        AddRepository(indexId);
        ExistingRelease("1.0.00");
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { Tag });
        RegistryServes(NamedDigest);

        await SyncAsync();

        (await ReleaseRecordedAsync("1.0.00")).Should().BeFalse();
    }

    [Fact]
    public async Task A_tag_that_is_not_a_version_is_not_offered_by_an_index_owned_repository()
    {
        AddRepository(indexId);
        ExistingRelease("latest");
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { "latest", Tag });
        RegistryServes(NamedDigest);
        RegistryServesTheListedManifestAt("latest", OtherDigest);

        await SyncAsync();

        (await ReleaseRecordedAsync("latest")).Should().BeFalse();
    }

    [Fact]
    public async Task A_standalone_repository_offers_every_version_the_registry_tags()
    {
        AddRepository(ownerIndexId: null);
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { "99.0.0", Tag });
        RegistryServes(OtherDigest, "99.0.0");
        RegistryServes(OtherDigest);

        await SyncAsync();

        (await ReleaseRecordedAsync("99.0.0")).Should().BeTrue();
    }

    [Fact]
    public async Task An_index_owned_repository_refuses_a_release_whose_manifest_is_not_the_one_the_index_names()
    {
        AddRepository(indexId);
        RegistryServes(OtherDigest);

        await SyncAsync();

        (await ReleaseRecordedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_index_owned_repository_records_a_release_whose_manifest_is_the_one_the_index_names()
    {
        AddRepository(indexId);
        RegistryServes(NamedDigest.ToUpperInvariant().Replace("SHA256:", "sha256:", StringComparison.Ordinal));

        await SyncAsync();

        (await ReleaseRecordedAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_refused_release_is_recorded_once_the_registry_serves_the_named_manifest()
    {
        AddRepository(indexId);
        RegistryServes(OtherDigest);
        await SyncAsync();

        RegistryServes(NamedDigest);
        await SyncAsync();

        (await ReleaseRecordedAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_standalone_repository_is_not_held_to_an_index_digest()
    {
        AddRepository(ownerIndexId: null);
        RegistryServes(OtherDigest);

        await SyncAsync();

        (await ReleaseRecordedAsync()).Should().BeTrue();
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            auditWriter,
            Substitute.For<IPluginInstanceManager>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(Now),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient,
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
                Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            logger,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: memo,
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

}
