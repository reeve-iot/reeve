using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Blueprints;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Repositories.Sync;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Reeve.Infrastructure.Widgets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class RepositoryCredentialAttachWiringTests
{
    private const string Mismatch = RepositoryCredentialAttachRefusedException.HostMismatchReason;

    private const string Unreadable = RepositoryCredentialAttachRefusedException.HostUnreadableReason;

    private static readonly string[] Hosts =
    [
        "github.com", "raw.githubusercontent.com", "gitlab.example.org", "gitlab.other.org", "ghcr.io", "registry.example.org",
    ];

    private sealed class NullRecorder : IBlockedEgressRecorder
    {
        public void Record(BlockedEgressSignal signal) { }
    }

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    internal static ReeveDbContext InMemoryDb() => new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    private static RepositoryHostPolicy HostPolicy() =>
        new(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = Hosts }));

    private static SsrfGuard Guard() =>
        TestEgressAllowlistProvider.GuardWith(new TestAllowlist { AllowedHosts = Hosts.ToHashSet() });

    private static async Task<Guid> StoreCredentialAsync(ReeveDbContext db, string host, string? storedAs = null)
    {
        var credential = new RepositoryCredential(Guid.NewGuid(), host, "label", "encrypted", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.RepositoryCredentials.Add(credential);
        if (storedAs is not null)
            db.Entry(credential).Property(nameof(RepositoryCredential.Host)).CurrentValue = storedAs;
        await db.SaveChangesAsync();
        return credential.Id;
    }

    private static async Task AssertAttachAsync(Func<Task> act, string? refusalReason)
    {
        if (refusalReason is null)
            await act.Should().NotThrowAsync();
        else
            (await act.Should().ThrowAsync<RepositoryCredentialAttachRefusedException>()).Which.Reason.Should().Be(refusalReason);
    }

    internal static BlueprintRepositoryService Blueprints(ReeveDbContext db, IRepositorySyncs? syncs = null) => new(
        db: db, workflowDb: null!, settlements: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: Substitute.For<IAuditWriter>(),
        clock: new FixedClock(), httpClientFactory: null!,
        bindingValidator: null!, options: null!, objectStorageProvider: null!, authorizationService: null!,
        hostPolicy: HostPolicy(), credentialStore: null!, ssrfGuard: Guard(), blockedEgressRecorder: new NullRecorder(),
        scopeFactory: null!,
        indexesConfig: Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
        capabilities: DeploymentCapabilities.All, blockRegistry: null!,
        repositorySyncs: syncs ?? Substitute.For<IRepositorySyncs>(),
        marketplaceOptions: Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()),
        logger: NullLogger<BlueprintRepositoryService>.Instance, expressionNames: null!);

    internal static WidgetRepositoryService Widgets(ReeveDbContext db, IRepositorySyncs? syncs = null) => new(
        db: db, auditWriter: Substitute.For<IAuditWriter>(), clock: new FixedClock(), httpClientFactory: null!,
        objectStorageProvider: null!, hostPolicy: HostPolicy(), credentialStore: null!, ociClient: null!,
        ssrfGuard: Guard(), blockedEgressRecorder: new NullRecorder(),
        indexesConfig: Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
        capabilities: DeploymentCapabilities.All, repositorySyncs: syncs ?? Substitute.For<IRepositorySyncs>(), host: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    internal static PluginRepositoryAdministration Plugins(ReeveDbContext db, IRepositorySyncs? syncs = null)
    {
        var trustedKeys = Substitute.For<ITrustedKeysSource>();
        trustedKeys.ReadAsync(Arg.Any<CancellationToken>()).Returns(TrustedKeysConfig.Empty);
        return new PluginRepositoryAdministration(
            db, trustedKeys, Substitute.For<IAuthorizationService>(), Substitute.For<IAuditWriter>(), new FixedClock(), HostPolicy(),
            Substitute.For<IActivePluginUpdates>(), Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            DeploymentCapabilities.All, signatureRevalidation: null!, repositorySyncs: syncs ?? Substitute.For<IRepositorySyncs>(), workloads: null!, NullLogger<PluginRepositoryService>.Instance);
    }

    internal static ResourceIndexService Indexes(ReeveDbContext db, IRepositorySyncs? syncs = null)
    {
        var materialization = new ResourceIndexMaterializationService(db, HostPolicy(), new FixedClock(),
            Substitute.For<IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance,
            Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend()));
        var config = new IndexesConfigFromRows(db);
        return new ResourceIndexService(db, HostPolicy(), repositorySyncs: syncs ?? Substitute.For<IRepositorySyncs>(), materialization, Substitute.For<IAuditWriter>(),
            Guard(), new NullRecorder(), new FixedClock(), config, new ManagedIndexRows(db, config, materialization, new FixedClock()));
    }

    [Theory]
    [InlineData("gitlab.example.org", "https://gitlab.example.org/acme/blueprints", null)]
    [InlineData("github.com", "https://github.com/acme/blueprints", null)]
    [InlineData("gitlab.other.org", "https://gitlab.example.org/acme/blueprints", Mismatch)]
    [InlineData("gitlab.example.org", "https://github.com/acme/blueprints", Mismatch)]
    public async Task Adding_a_blueprint_repository_attaches_only_a_credential_for_its_host(string credentialHost, string url, string? refusal)
    {
        using var db = InMemoryDb();
        var credentialId = await StoreCredentialAsync(db, credentialHost);

        await AssertAttachAsync(
            () => Blueprints(db).AddRepositoryAsync(Guid.NewGuid(), new AddBlueprintRepositoryRequest("bp", url, "main", "Community", CredentialId: credentialId)),
            refusal);

        (await db.BlueprintRepositories.CountAsync()).Should().Be(refusal is null ? 1 : 0);
    }

    [Theory]
    [InlineData("gitlab.example.org", "https://gitlab.example.org/acme/widgets", "Release", null)]
    [InlineData("github.com", "https://github.com/acme/widgets", "Release", null)]
    [InlineData("gitlab.other.org", "https://gitlab.example.org/acme/widgets", "Release", Mismatch)]
    [InlineData("github.com", "ghcr.io/acme/widgets", "Oci", null)]
    [InlineData("registry.example.org", "ghcr.io/acme/widgets", "Oci", Mismatch)]
    public async Task Adding_a_widget_repository_attaches_only_a_credential_for_its_host(string credentialHost, string url, string provider, string? refusal)
    {
        using var db = InMemoryDb();
        var credentialId = await StoreCredentialAsync(db, credentialHost);

        await AssertAttachAsync(
            () => Widgets(db).AddRepositoryAsync(Guid.NewGuid(), new AddWidgetRepositoryRequest("w", url, "main", "Community", credentialId, Provider: provider)),
            refusal);

        (await db.WidgetRepositories.CountAsync()).Should().Be(refusal is null ? 1 : 0);
    }

    [Theory]
    [InlineData("github.com", "acme/plugin", "GitHub", null)]
    [InlineData("gitlab.example.org", "acme/plugin", "GitHub", Mismatch)]
    [InlineData("gitlab.example.org", "gitlab.example.org/group/plugin", "GitLab", null)]
    [InlineData("gitlab.other.org", "gitlab.example.org/group/plugin", "GitLab", Mismatch)]
    [InlineData("github.com", "ghcr.io/acme/plugin", "Oci", null)]
    [InlineData("registry.example.org", "ghcr.io/acme/plugin", "Oci", Mismatch)]
    public async Task Adding_a_plugin_repository_attaches_only_a_credential_for_its_host(string credentialHost, string slug, string provider, string? refusal)
    {
        using var db = InMemoryDb();
        var credentialId = await StoreCredentialAsync(db, credentialHost);

        await AssertAttachAsync(
            () => Plugins(db).AddRepositoryAsync(Guid.NewGuid(), new AddPluginRepositoryRequest(slug, "plugins", null, provider, credentialId)),
            refusal);

        (await db.PluginRepositories.CountAsync()).Should().Be(refusal is null ? 1 : 0);
    }

    [Theory]
    [InlineData("gitlab.example.org", "https://gitlab.example.org/acme/index.json", null, null)]
    [InlineData("github.com", "https://raw.githubusercontent.com/acme/index/main/index.json", null, null)]
    [InlineData("gitlab.other.org", "https://gitlab.example.org/acme/index.json", null, Mismatch)]
    [InlineData("gitlab.example.org", "https://gitlab.example.org/acme/index.json", "https://gitlab.example.org/group", Unreadable)]
    public async Task Adding_an_index_attaches_only_a_credential_for_its_host(string credentialHost, string url, string? legacyStoredHost, string? refusal)
    {
        using var db = InMemoryDb();
        var credentialId = await StoreCredentialAsync(db, credentialHost, legacyStoredHost);

        await AssertAttachAsync(
            () => Indexes(db).AddIndexAsync(Guid.NewGuid(), new AddResourceIndexRequest("idx", url, "main", 0, credentialId), CancellationToken.None),
            refusal);

        (await db.ResourceIndexes.CountAsync()).Should().Be(refusal is null ? 1 : 0);
    }

    private const string LegacyUrl = "https://raw.githubusercontent.com/acme/index/main/index.json";

    private static async Task<ResourceIndex> SeedLegacyIndexAsync(ReeveDbContext db, Guid credentialId)
    {
        var index = new ResourceIndex(Guid.NewGuid(), "idx", LegacyUrl, "main", 0, credentialId, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();
        return index;
    }

    [Theory]
    [InlineData(LegacyUrl)]
    [InlineData("https://RAW.GithubUserContent.com:443/acme/index/main/index.json")]
    public async Task Renaming_an_index_whose_stored_attachment_fails_the_attach_rule_is_accepted_when_the_pair_is_unchanged(string sentUrl)
    {
        using var db = InMemoryDb();
        var credentialId = await StoreCredentialAsync(db, "ghcr.io");
        var index = await SeedLegacyIndexAsync(db, credentialId);

        var renamed = await Indexes(db).UpdateIndexAsync(
            Guid.NewGuid(), index.Id,
            new UpdateResourceIndexRequest("renamed", sentUrl, "main", 5, credentialId, null, null), CancellationToken.None);

        renamed.Name.Should().Be("renamed");
        renamed.CredentialId.Should().Be(credentialId);
    }

    [Theory]
    [InlineData("https://gitlab.example.org/acme/index.json", false)]
    [InlineData("https://gitlab.other.org/acme/index.json", false)]
    [InlineData("https://raw.githubusercontent.com/acme/other/main/index.json", true)]
    public async Task Changing_the_url_of_an_index_checks_the_attached_credential_against_the_new_url(string newUrl, bool accepted)
    {
        using var db = InMemoryDb();
        var credentialId = await StoreCredentialAsync(db, "github.com");
        var index = await SeedLegacyIndexAsync(db, credentialId);

        await AssertAttachAsync(
            () => Indexes(db).UpdateIndexAsync(
                Guid.NewGuid(), index.Id, new UpdateResourceIndexRequest(null, newUrl, null, null, credentialId, null, null), CancellationToken.None),
            accepted ? null : Mismatch);

        (await db.ResourceIndexes.AsNoTracking().SingleAsync()).Url.Should().Be(accepted ? newUrl : LegacyUrl);
    }

    [Theory]
    [InlineData("gitlab.example.org", false)]
    [InlineData("raw.githubusercontent.com", true)]
    public async Task Attaching_another_credential_to_an_index_checks_it_against_the_unchanged_url(string newCredentialHost, bool accepted)
    {
        using var db = InMemoryDb();
        var index = await SeedLegacyIndexAsync(db, await StoreCredentialAsync(db, "ghcr.io"));
        var newCredentialId = await StoreCredentialAsync(db, newCredentialHost);

        await AssertAttachAsync(
            () => Indexes(db).UpdateIndexAsync(
                Guid.NewGuid(), index.Id, new UpdateResourceIndexRequest(null, LegacyUrl, null, null, newCredentialId, null, null), CancellationToken.None),
            accepted ? null : Mismatch);

        (await db.ResourceIndexes.AsNoTracking().SingleAsync()).CredentialId.Should().Be(accepted ? newCredentialId : index.CredentialId);
    }
}
