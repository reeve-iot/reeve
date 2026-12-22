using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Repositories.Sync;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceCustomRepositoriesTests : IDisposable
{
    private const string Slug = "registry.example/reeve/reeve-plugin-matter";
    private static readonly DateTimeOffset Now = new(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly DeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.CustomRepositories);

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IRepositorySyncs repositorySyncs = Substitute.For<IRepositorySyncs>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid customRepoId = Guid.NewGuid();
    private readonly Guid indexRepoId = Guid.NewGuid();

    public PluginRepositoryServiceCustomRepositoriesTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        repositorySyncs.SyncAsync(default, default, default, default, default).ReturnsForAnyArgs(new RepositorySyncResult.Synced());

        db.PluginRepositories.Add(new PluginRepository(
            customRepoId, Slug, "Custom", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositories.Add(new PluginRepository(
            indexRepoId, "registry.example/reeve/reeve-plugin-zwave", "Index", null, true, PluginRepositoryProvider.Oci,
            actorId, DateTimeOffset.UnixEpoch, ownerIndexId: Guid.NewGuid()));
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    private static string NewKey()
    {
        var bytes = new byte[1952];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes);
    }

    private Task<bool> RepositoryExistsAsync(Guid id) => db.PluginRepositories.AsNoTracking().AnyAsync(r => r.Id == id);

    private static async Task AssertSwitchedOffAsync(Func<Task> act)
    {
        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be(CapabilitySwitches.CustomRepositories.Capability);
    }

    [Fact]
    public async Task Adding_a_repository_is_refused_while_the_switch_is_off_and_adds_nothing()
    {
        var service = CreateService(Off);

        await AssertSwitchedOffAsync(() => service.AddRepositoryAsync(
            actorId, new AddPluginRepositoryRequest("acme/reeve-foo", "Foo", null, "GitHub", null)));

        (await db.PluginRepositories.CountAsync()).Should().Be(2);
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task Adding_a_repository_works_while_the_switch_is_on()
    {
        var added = await CreateService(DeploymentCapabilities.All).AddRepositoryAsync(
            actorId, new AddPluginRepositoryRequest("acme/reeve-foo", "Foo", null, "GitHub", null));

        added.Slug.Should().Be("acme/reeve-foo");
        (await db.PluginRepositories.CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task Removing_a_repository_that_no_index_owns_is_refused_while_the_switch_is_off()
    {
        var service = CreateService(Off);

        await AssertSwitchedOffAsync(() => service.DeleteRepositoryAsync(actorId, customRepoId));

        (await RepositoryExistsAsync(customRepoId)).Should().BeTrue();
    }

    [Fact]
    public async Task Removing_a_repository_that_no_index_owns_works_while_the_switch_is_on()
    {
        await CreateService(DeploymentCapabilities.All).DeleteRepositoryAsync(actorId, customRepoId);

        (await RepositoryExistsAsync(customRepoId)).Should().BeFalse();
    }

    [Fact]
    public async Task Removing_an_index_repository_stays_open_while_the_switch_is_off()
    {
        await CreateService(Off).DeleteRepositoryAsync(actorId, indexRepoId);

        (await RepositoryExistsAsync(indexRepoId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_users_sync_of_a_repository_that_no_index_owns_is_refused_while_the_switch_is_off()
    {
        var service = CreateService(Off);

        await AssertSwitchedOffAsync(() => service.SyncRepositoryAsync(actorId, customRepoId));

        await repositorySyncs.DidNotReceiveWithAnyArgs().SyncAsync(default, default, default, default, default);
    }

    [Fact]
    public async Task A_users_sync_of_a_repository_that_no_index_owns_proceeds_while_the_switch_is_on()
    {
        var service = CreateService(DeploymentCapabilities.All);

        await service.SyncRepositoryAsync(actorId, customRepoId);

        await repositorySyncs.Received(1).SyncAsync(
            RepositorySyncKind.Plugin, customRepoId, actorId, RepositorySyncTrigger.Requested, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_users_manual_sync_of_an_index_repository_stays_open_while_the_switch_is_off()
    {
        var service = CreateService(Off);

        await service.SyncRepositoryAsync(actorId, indexRepoId);

        await repositorySyncs.Received(1).SyncAsync(
            RepositorySyncKind.Plugin, indexRepoId, actorId, RepositorySyncTrigger.Requested, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_system_sync_is_not_refused_for_either_kind_of_repository_while_the_switch_is_off()
    {
        var service = CreateService(Off);

        await service.SyncRepositorySystemAsync(customRepoId);
        await service.SyncRepositorySystemAsync(indexRepoId);

        await repositorySyncs.Received(1).SyncAsync(
            RepositorySyncKind.Plugin, customRepoId, null, RepositorySyncTrigger.Requested, Arg.Any<CancellationToken>());
        await repositorySyncs.Received(1).SyncAsync(
            RepositorySyncKind.Plugin, indexRepoId, null, RepositorySyncTrigger.Requested, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_sync_that_did_not_succeed_reaches_the_caller_as_the_refusal_it_was()
    {
        var service = CreateService(DeploymentCapabilities.All);
        async Task<Exception?> OutcomeAsync(RepositorySyncResult result)
        {
            repositorySyncs.SyncAsync(default, default, default, default, default).ReturnsForAnyArgs(result);
            return await Record.ExceptionAsync(() => service.SyncRepositoryAsync(actorId, customRepoId));
        }

        (await OutcomeAsync(new RepositorySyncResult.NotFound())).Should().BeOfType<PluginInstallFailedException>()
            .Which.Reason.Should().Be(PluginRepositoryService.RepositoryNotFoundCode);
        var refused = (await OutcomeAsync(new RepositorySyncResult.Refused("host_not_allowed", "Not that host."))).Should().BeOfType<PluginInstallFailedException>().Which;
        refused.Reason.Should().Be("host_not_allowed");
        refused.Message.Should().Be("Not that host.");
        (await OutcomeAsync(new RepositorySyncResult.Failed("The registry is down."))).Should().BeOfType<PluginInstallFailedException>()
            .Which.Message.Should().Be("The registry is down.");
        (await OutcomeAsync(new RepositorySyncResult.Refused(RepositorySyncFailure.DatabaseFaultCode, RepositorySyncFailure.DatabaseFaultMessage)))
            .Should().BeOfType<InvalidOperationException>("a database fault is no refusal of the repository");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pinning_a_signing_key_is_refused_on_any_repository_while_the_switch_is_off(bool indexOwned)
    {
        var id = indexOwned ? indexRepoId : customRepoId;
        var service = CreateService(Off);

        await AssertSwitchedOffAsync(() => service.SetSigningKeyAsync(
            actorId, id, new SetPluginRepositorySigningKeyRequest(NewKey(), null)));

        (await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == id)).PublicKeyMlDsa65.Should().BeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Clearing_a_signing_key_is_refused_on_any_repository_while_the_switch_is_off(bool indexOwned)
    {
        var id = indexOwned ? indexRepoId : customRepoId;
        var key = NewKey();
        await CreateService(DeploymentCapabilities.All).SetSigningKeyAsync(actorId, id, new SetPluginRepositorySigningKeyRequest(key, null));
        var service = CreateService(Off);

        await AssertSwitchedOffAsync(() => service.SetSigningKeyAsync(
            actorId, id, new SetPluginRepositorySigningKeyRequest(null, null)));

        (await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == id)).PublicKeyMlDsa65.Should().Be(key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pinning_a_signing_key_works_on_any_repository_while_the_switch_is_on(bool indexOwned)
    {
        var id = indexOwned ? indexRepoId : customRepoId;
        var key = NewKey();

        await CreateService(DeploymentCapabilities.All).SetSigningKeyAsync(actorId, id, new SetPluginRepositorySigningKeyRequest(key, "acme"));

        (await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == id)).PublicKeyMlDsa65.Should().Be(key);
    }

    [Fact]
    public async Task Listing_repositories_and_releases_stays_open_while_the_switch_is_off()
    {
        var service = CreateService(Off);

        (await service.ListRepositoriesAsync(actorId)).Should().HaveCount(2);
        (await service.ListReleasesAsync(actorId, customRepoId)).Should().BeEmpty();
    }

    private PluginRepositoryService CreateService(IDeploymentCapabilities capabilities)
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            audit,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(Now),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<IOciArtifactClient>(),
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginSensitiveConfigMigrationRunner>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            repositorySyncs: repositorySyncs,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            capabilities: capabilities, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }


    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}
