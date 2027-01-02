using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Widgets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Widgets;

public sealed class WidgetRepositoryServiceIndexDigestTests : IDisposable
{
    private const string Url = "registry.example/reeve/reeve-widgets/climate-comfort";
    private const string Tag = "1.0.1";
    private const string NamedDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherDigest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string LayerDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";

    private const string ConfigBlob = """
    {"id":"climate-comfort","name":"Climate comfort","version":"1.0.1","manifestFile":"widget.json","bundleFiles":["index.js"],"checksum":"sha256:x"}
    """;

    private readonly ReeveDbContext db;
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly Guid indexId = Guid.NewGuid();
    private readonly WidgetRepository repo;

    public WidgetRepositoryServiceIndexDigestTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        var creator = Guid.NewGuid();
        db.ResourceIndexes.Add(new ResourceIndex(indexId, "Official", "https://index.example/index.json", "main",
            priority: 100, credentialId: null, createdByUserId: creator, createdAtUtc: DateTimeOffset.UnixEpoch));
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, "widget", "climate-comfort", "oci", null,
            $"{Url}:{Tag}", Tag, NamedDigest, yanked: false, reason: null, fetchedAtUtc: DateTimeOffset.UnixEpoch));
        repo = new WidgetRepository(Guid.NewGuid(), "climate-comfort", Url, "main", "/", null, true, WidgetTrustLevel.Verified,
            creator, DateTimeOffset.UnixEpoch, ownerIndexId: indexId);
        db.WidgetRepositories.Add(repo);
        db.SaveChanges();

        ociClient.ListTagsAsync(Url, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { Tag });
        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns<byte[]>(_ => throw new OciPullException("layer not served in this test"));
    }

    public void Dispose() => db.Dispose();

    private void RegistryServes(string manifestDigest)
        => ociClient.GetPluginDescriptorAsync($"{Url}:{Tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new OciPluginDescriptor(Encoding.UTF8.GetBytes(ConfigBlob), "application/json",
                LayerDigest, "application/vnd.reeve.widget.layer.v1.tar", manifestDigest));

    private void IndexListsVersion(string version)
    {
        db.ResourceIndexEntries.RemoveRange(db.ResourceIndexEntries);
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, "widget", "climate-comfort", "oci", null,
            $"{Url}:{Tag}", version, NamedDigest, yanked: false, reason: null, fetchedAtUtc: DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private WidgetRepositoryService Service() => new(
        db: db, auditWriter: Substitute.For<IAuditWriter>(), clock: Substitute.For<ISystemClock>(), httpClientFactory: null!,
        objectStorageProvider: null!, hostPolicy: null!, credentialStore: Substitute.For<IRepositoryCredentialStore>(),
        ociClient: ociClient, ssrfGuard: null!, blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(), capabilities: DeploymentCapabilities.All, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), host: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    [Fact]
    public async Task An_index_owned_widget_whose_manifest_is_not_the_one_the_index_names_is_refused_before_its_layer_is_pulled()
    {
        RegistryServes(OtherDigest);

        var act = () => Service().SyncRepositoryInternalAsync(repo, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidWidgetManifestException>();
        await ociClient.DidNotReceive().PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_index_owned_widget_syncs_the_version_its_index_lists_not_a_newer_tag()
    {
        ociClient.ListTagsAsync(Url, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { "99.0.0", Tag });
        RegistryServes(NamedDigest);

        await Record.ExceptionAsync(() => Service().SyncRepositoryInternalAsync(repo, CancellationToken.None));

        await ociClient.DidNotReceive().GetPluginDescriptorAsync($"{Url}:99.0.0", Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await ociClient.Received(1).PullBlobAsync($"{Url}:{Tag}", LayerDigest, Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("1.0.01")]
    [InlineData("1.0.1+build")]
    public async Task An_index_owned_widget_does_not_pull_an_alias_of_the_listed_version(string alias)
    {
        ociClient.ListTagsAsync(Url, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { alias, Tag });
        RegistryServes(NamedDigest);

        await Record.ExceptionAsync(() => Service().SyncRepositoryInternalAsync(repo, CancellationToken.None));

        await ociClient.DidNotReceive().GetPluginDescriptorAsync($"{Url}:{alias}", Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await ociClient.Received(1).PullBlobAsync($"{Url}:{Tag}", LayerDigest, Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.0.01")]
    public async Task An_index_owned_widget_whose_listed_version_is_not_tagged_is_a_sync_error_and_pulls_nothing(string otherTag)
    {
        ociClient.ListTagsAsync(Url, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { otherTag });

        var act = () => Service().SyncRepositoryInternalAsync(repo, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidWidgetManifestException>();
        repo.LastSyncError.Should().NotBeNull();
        await ociClient.DidNotReceive().GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await ociClient.DidNotReceive().PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_widget_repository_the_registry_does_not_have_is_a_sync_error()
    {
        OciReference.TryParse($"{Url}:{Tag}", out var reference).Should().BeTrue();
        ociClient.ListTagsAsync(Url, Arg.Any<string?>(), Arg.Any<CancellationToken>()).ThrowsAsync(new OciRepositoryNotFoundException(reference));

        var act = () => Service().SyncRepositoryInternalAsync(repo, CancellationToken.None);

        await act.Should().ThrowAsync<OciRepositoryNotFoundException>();
        repo.LastSyncError.Should().Contain($"'{Url}' was not found");
    }

    [Theory]
    [InlineData("nightly")]
    [InlineData("2026.11.20.1")]
    [InlineData("1.0.1+build")]
    public async Task A_listed_version_no_tag_can_carry_is_a_sync_error_and_pulls_nothing(string listed)
    {
        IndexListsVersion(listed);
        ociClient.ListTagsAsync(Url, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { "9.0.0", Tag });
        RegistryServes(NamedDigest);

        var act = () => Service().SyncRepositoryInternalAsync(repo, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidWidgetManifestException>();
        repo.LastSyncError.Should().Contain(listed);
        await ociClient.DidNotReceive().GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_index_owned_widget_whose_manifest_is_the_one_the_index_names_goes_on_to_pull_its_layer()
    {
        RegistryServes(NamedDigest);

        var act = () => Service().SyncRepositoryInternalAsync(repo, CancellationToken.None);

        await act.Should().ThrowAsync<OciPullException>();
        await ociClient.Received(1).PullBlobAsync($"{Url}:{Tag}", LayerDigest, Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());
    }
}
