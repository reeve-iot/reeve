using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Repositories.Sync;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryNotOnHostTests
{
    private readonly string databaseName = Guid.NewGuid().ToString();
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly HostWithoutTheRepository host = new();
    private readonly DirectRepositorySyncs syncs;

    public PluginRepositoryNotOnHostTests()
    {
        clock.UtcNow.Returns(_ => time.GetUtcNow());
        syncs = new DirectRepositorySyncs(() => CreateService(NewDb()));
    }

    [Theory]
    [InlineData(PluginRepositoryProvider.GitHub, "acme/mistyped")]
    [InlineData(PluginRepositoryProvider.GitLab, "gitlab.example.com/acme/mistyped")]
    [InlineData(PluginRepositoryProvider.Oci, "registry.example.com/acme/mistyped")]
    public async Task A_sync_by_hand_says_that_the_host_does_not_have_the_repository(PluginRepositoryProvider provider, string slug)
    {
        var id = await AddAsync(provider, slug);

        var sync = () => CreateService(NewDb()).SyncRepositoryAsync(Guid.NewGuid(), id);

        var refusal = (await sync.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        refusal.Reason.Should().Be(PluginRepositoryService.RepositoryNotOnHostCode);
        refusal.Message.Should().Contain($"'{slug}' was not found or is private");
    }

    [Theory]
    [InlineData(PluginRepositoryProvider.GitHub, "acme/mistyped")]
    [InlineData(PluginRepositoryProvider.GitLab, "gitlab.example.com/acme/mistyped")]
    [InlineData(PluginRepositoryProvider.Oci, "registry.example.com/acme/mistyped")]
    public async Task The_periodic_sync_waits_longer_after_every_answer_that_the_host_does_not_have_the_repository(
        PluginRepositoryProvider provider, string slug)
    {
        await AddAsync(provider, slug);
        var memory = new CatalogueMemory();
        await RunCatalogueAsync(memory);
        host.Requests.Should().Be(1);

        var asked = 1;
        foreach (var minutes in new[] { 5, 10, 20, 40 })
        {
            time.Advance(TimeSpan.FromMinutes(minutes - 1));
            await RunCatalogueAsync(memory);
            host.Requests.Should().Be(asked, $"the retry waits {minutes} minutes");

            time.Advance(TimeSpan.FromMinutes(1));
            await RunCatalogueAsync(memory);
            host.Requests.Should().Be(++asked);
        }
    }

    private async Task<Guid> AddAsync(PluginRepositoryProvider provider, string slug)
    {
        await using var db = NewDb();
        var repository = new PluginRepository(Guid.NewGuid(), slug, "Mistyped", null, true, provider, Guid.NewGuid(), time.GetUtcNow());
        db.PluginRepositories.Add(repository);
        await db.SaveChangesAsync();
        return repository.Id;
    }

    private async Task RunCatalogueAsync(CatalogueMemory memory)
    {
        await using var db = NewDb();
        var indexes = new IndexesConfigFromRows(db);
        await new CatalogueStep(
            db, indexes, new ManagedIndexRows(db, indexes, null!, clock), Substitute.For<IPluginSystemUserResolver>(), syncs, memory, time,
            NullLogger<CatalogueStep>.Instance).RunAsync(CancellationToken.None);
    }

    private ReeveDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options);

    private PluginRepositoryService CreateService(ReeveDbContext db)
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["gitlab.example.com"] }));
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(Arg.Any<string>())
            .Returns(_ => new HttpClient(host, disposeHandler: false) { BaseAddress = new Uri("https://api.github.com/") });

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Substitute.For<IAuthorizationService>(),
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            pluginsOptions,
            clock,
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            new OciArtifactClient(new HttpClient(host, disposeHandler: false), hostPolicy, new OciRegistryTokenCache(clock), NullLogger<OciArtifactClient>.Instance),
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginTypeView>(),
            Reeve.Tests.Shared.TestPluginRegistry.Of(),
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
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            repositorySyncs: syncs,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            capabilities: DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class HostWithoutTheRepository : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
