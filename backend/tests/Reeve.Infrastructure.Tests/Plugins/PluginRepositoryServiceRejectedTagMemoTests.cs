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

public sealed class PluginRepositoryServiceRejectedTagMemoTests : IDisposable
{
    private const string OciHost = "registry.example";
    private const string Slug = $"{OciHost}/reeve/reeve-plugin-matter";
    private const string Tag = "1.0.0";
    private const string DigestA = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string DigestC = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string DigestB = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static readonly DateTimeOffset Now = new(2026, 7, 21, 19, 7, 4, TimeSpan.Zero);

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly CapturingLogger logger = new();
    private readonly RejectedOciTagMemo memo = new();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();

    public PluginRepositoryServiceRejectedTagMemoTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        db.PluginRepositories.Add(new PluginRepository(
            repoId, Slug, "Matter", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();

        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { Tag });
    }

    public void Dispose() => db.Dispose();

    private const string InvalidManifest = """
    {
      "pluginTypeId": "matter",
      "version": "1.0.0",
      "displayName": "Matter",
      "dllAssetName": "Matter.dll",
      "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1",
      "minSdkVersion": "not-a-version"
    }
    """;

    private const string UndeclaredManifest = """
    {
      "pluginTypeId": "matter",
      "version": "1.0.0",
      "displayName": "Matter",
      "dllAssetName": "Matter.dll",
      "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
    }
    """;

    private static readonly string ValidManifest = WithDeclaration(UndeclaredManifest, PluginFixtureEntry.DeclaredSection);

    private static OciPluginDescriptor Descriptor(string manifestJson, string manifestDigest) =>
        new(Encoding.UTF8.GetBytes(manifestJson), "application/json",
            "sha256:1111111111111111111111111111111111111111111111111111111111111111",
            "application/vnd.reeve.plugin.layer.v1.tar", manifestDigest);

    private void RegistryServes(string manifestJson, string digest)
    {
        ociClient.ResolveManifestDigestAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(digest);
        ociClient.GetPluginDescriptorAsync($"{Slug}:{Tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Descriptor(manifestJson, digest));
    }

    private Task SyncAsync() => CreateService().SyncInternalAsync(repoId, actorId, CancellationToken.None);

    private Task DescriptorPulls(int times) =>
        ociClient.Received(times).GetPluginDescriptorAsync($"{Slug}:{Tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>());

    private int ManifestInvalidWarnings => logger.Entries.Count(e =>
        e.Level == LogLevel.Warning && e.Message.Contains("invalid manifest", StringComparison.Ordinal));

    private static readonly string RepublishedManifest = WithDeclaration(
        UndeclaredManifest.Replace("\"Matter\"", "\"Matter (republished)\"", StringComparison.Ordinal), PluginFixtureEntry.DeclaredSection);

    private async Task<PluginRepositoryRelease> ReleaseAfterRepublishAsync(bool installed)
    {
        RegistryServes(ValidManifest, DigestA);
        await SyncAsync();
        if (installed)
        {
            db.PluginInstallations.Add(new PluginInstallation(repoId, "matter", Tag, actorId, Now));
            await db.SaveChangesAsync();
        }

        ociClient.ResolveManifestDigestAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(DigestB);
        ociClient.GetPluginDescriptorAsync($"{Slug}:{Tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new OciPluginDescriptor(Encoding.UTF8.GetBytes(RepublishedManifest), "application/json",
                "sha256:2222222222222222222222222222222222222222222222222222222222222222",
                "application/vnd.reeve.plugin.layer.v1.tar", DigestB));
        await SyncAsync();
        db.ChangeTracker.Clear();
        return await db.PluginRepositoryReleases.AsNoTracking().SingleAsync(r => r.RepositoryId == repoId && r.Version == Tag);
    }

    [Fact]
    public async Task A_republished_installed_version_keeps_the_manifest_and_artifact_it_was_installed_with()
    {
        var release = await ReleaseAfterRepublishAsync(installed: true);

        JsonElement.Parse(release.ManifestJson).GetProperty("displayName").GetString().Should().Be("Matter");
        release.Sha256.Should().Be(new string('1', 64));
        await SyncAsync();
        logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("republished installed version"))
            .Should().Be(1, "a republished version is warned about once, not on every sync");
    }

    [Fact]
    public async Task A_republished_version_nobody_installed_takes_the_new_content()
    {
        var release = await ReleaseAfterRepublishAsync(installed: false);

        JsonElement.Parse(release.ManifestJson).GetProperty("displayName").GetString().Should().Be("Matter (republished)");
        release.Sha256.Should().Be(new string('2', 64));
    }

    [Fact]
    public async Task An_accepted_tag_at_an_unchanged_digest_is_not_pulled_again_and_keeps_its_release()
    {
        RegistryServes(ValidManifest, DigestA);

        await SyncAsync();
        await SyncAsync();
        await SyncAsync();

        await DescriptorPulls(1);
        (await db.PluginRepositoryReleases.AsNoTracking().SingleAsync()).Version.Should().Be(Tag);
    }

    [Fact]
    public async Task An_unchanged_tag_whose_digest_the_owning_index_now_contradicts_is_refused()
    {
        RegistryServes(ValidManifest, DigestA);
        var indexId = await OwnByIndexAsync(($"{Slug}:{Tag}", Tag, false));
        await SyncAsync();
        (await db.PluginRepositoryReleases.AsNoTracking().CountAsync(r => r.Version == Tag)).Should().Be(1);

        db.ResourceIndexEntries.Remove(await db.ResourceIndexEntries.SingleAsync(e => e.IndexId == indexId));
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, "plugin", "Matter", "oci", null,
            $"{Slug}:{Tag}", Tag, DigestB, false, null, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        await SyncAsync();

        (await db.PluginRepositoryReleases.AsNoTracking().CountAsync(r => r.Version == Tag)).Should().Be(0);
    }

    private async Task<Guid> OwnByIndexAsync(params (string? Ref, string? Version, bool Yanked)[] entries)
    {
        var index = new ResourceIndex(Guid.NewGuid(), "Official", "https://index.example/index.json", "main", 100, null, actorId, DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        foreach (var (reference, version, yanked) in entries)
            db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), index.Id, "plugin", "Matter",
                reference is null ? null : "oci", null, reference, version, null, yanked, null, DateTimeOffset.UnixEpoch));
        (await db.PluginRepositories.SingleAsync(r => r.Id == repoId)).SetOwnerIndex(index.Id);
        await db.SaveChangesAsync();
        return index.Id;
    }

    private async Task<bool> ReleaseIsYankedAsync() =>
        (await db.PluginRepositoryReleases.AsNoTracking().SingleAsync(r => r.Version == Tag)).IsYanked;

    [Fact]
    public async Task A_version_the_owning_index_yanks_is_written_yanked_and_cleared_when_the_index_lifts_it()
    {
        RegistryServes(ValidManifest, DigestA);
        var indexId = await OwnByIndexAsync(($"{Slug}:{Tag}", Tag, true));

        await SyncAsync();
        (await ReleaseIsYankedAsync()).Should().BeTrue();

        var entry = await db.ResourceIndexEntries.SingleAsync(e => e.IndexId == indexId);
        db.ResourceIndexEntries.Remove(entry);
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, "plugin", "Matter", "oci", null,
            $"{Slug}:{Tag}", Tag, null, false, null, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        await SyncAsync();
        (await ReleaseIsYankedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_yank_stays_on_its_version_when_the_entry_moves_on_to_the_fix_release()
    {
        RegistryServes(ValidManifest, DigestA);
        var indexId = await OwnByIndexAsync(($"{Slug}:{Tag}", Tag, true));
        await SyncAsync();

        db.ResourceIndexEntries.Remove(await db.ResourceIndexEntries.SingleAsync(e => e.IndexId == indexId));
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, "plugin", "Matter", "oci", null,
            $"{Slug}:2.0.0", "2.0.0", null, false, null, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        await SyncAsync();

        (await ReleaseIsYankedAsync()).Should().BeTrue("only an entry listing this version un-yanked lifts its yank");
    }

    [Theory]
    [InlineData("entry_removed")]
    [InlineData("repository_left_index")]
    [InlineData("all_versions_yank_lifted")]
    [InlineData("another_index_took_over")]
    public async Task A_yank_the_owning_index_no_longer_holds_is_cleared(string lift)
    {
        RegistryServes(ValidManifest, DigestA);
        var indexId = lift == "all_versions_yank_lifted"
            ? await OwnByIndexAsync((null, null, true))
            : await OwnByIndexAsync(($"{Slug}:{Tag}", Tag, true));
        await SyncAsync();
        (await ReleaseIsYankedAsync()).Should().BeTrue();

        if (lift == "another_index_took_over")
            await OwnByIndexAsync(($"{Slug}:2.0.0", "2.0.0", false));
        else
            db.ResourceIndexEntries.RemoveRange(await db.ResourceIndexEntries.Where(e => e.IndexId == indexId).ToListAsync());
        if (lift == "repository_left_index")
        {
            db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, "plugin", "Matter", "oci", null,
                $"{Slug}:{Tag}", Tag, null, true, null, DateTimeOffset.UnixEpoch));
            (await db.PluginRepositories.SingleAsync(r => r.Id == repoId)).SetOwnerIndex(null);
        }
        if (lift == "all_versions_yank_lifted")
            db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, "plugin", "Matter", null, null,
                null, null, null, false, null, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        await SyncAsync();

        (await ReleaseIsYankedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_yanked_entry_without_a_source_or_version_yanks_every_version_of_the_repository_it_created()
    {
        RegistryServes(ValidManifest, DigestA);
        await OwnByIndexAsync((null, null, true));

        await SyncAsync();

        (await ReleaseIsYankedAsync()).Should().BeTrue("the entry id names the repository the index created, and no version means all of them");
    }

    [Fact]
    public async Task A_yank_of_another_version_leaves_this_release_offered()
    {
        RegistryServes(ValidManifest, DigestA);
        await OwnByIndexAsync(($"{Slug}:2.0.0", "2.0.0", true));

        await SyncAsync();

        (await ReleaseIsYankedAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_accepted_tag_that_is_re_pushed_is_pulled_again()
    {
        RegistryServes(ValidManifest, DigestA);
        await SyncAsync();

        RegistryServes(ValidManifest, DigestB);
        await SyncAsync();

        await DescriptorPulls(2);
    }

    [Fact]
    public async Task A_re_pushed_tag_whose_walk_was_discarded_is_pulled_again_on_the_next_walk()
    {
        RegistryServes(ValidManifest, DigestA);
        await SyncAsync();

        using var lockLost = new CancellationTokenSource();
        ociClient.ResolveManifestDigestAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(DigestB);
        ociClient.GetPluginDescriptorAsync($"{Slug}:{Tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                lockLost.Cancel();
                return Descriptor(ValidManifest, DigestB);
            });
        await CreateService().SyncInternalAsync(repoId, actorId, CancellationToken.None, lockLost.Token);

        RegistryServes(ValidManifest, DigestB);
        await SyncAsync();

        await DescriptorPulls(3);
    }

    [Fact]
    public async Task A_rejected_tag_at_an_unchanged_digest_is_neither_pulled_nor_logged_again()
    {
        RegistryServes(InvalidManifest, DigestA);

        await SyncAsync();
        await SyncAsync();
        await SyncAsync();

        await DescriptorPulls(1);
        ManifestInvalidWarnings.Should().Be(1, "only the first evaluation of an unchanged tag may warn");
    }

    [Fact]
    public async Task Tags_rejected_for_one_reason_in_a_sync_share_one_warning_that_names_each_of_them()
    {
        string[] tags = ["1.0.2", "1.0.1", "1.0.0"];
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(tags);
        foreach (var tag in tags)
            ociClient.GetPluginDescriptorAsync($"{Slug}:{tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Descriptor(InvalidManifest, DigestA));

        await SyncAsync();

        ManifestInvalidWarnings.Should().Be(1);
        logger.Entries.Single(e => e.Level == LogLevel.Warning && e.Message.Contains("invalid manifest", StringComparison.Ordinal))
            .Message.Should().Contain("3 tag(s)").And.Contain("1.0.2, 1.0.1, 1.0.0");
    }

    [Fact]
    public async Task A_rejected_tag_is_pulled_again_when_the_registry_reports_no_digest_to_compare()
    {
        ociClient.ResolveManifestDigestAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        ociClient.GetPluginDescriptorAsync($"{Slug}:{Tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Descriptor(InvalidManifest, DigestA));

        await SyncAsync();
        await SyncAsync();

        await DescriptorPulls(2);
    }

    [Fact]
    public async Task A_rejected_tag_that_moves_to_a_new_digest_is_evaluated_again_and_can_become_valid()
    {
        RegistryServes(InvalidManifest, DigestA);
        await SyncAsync();

        RegistryServes(ValidManifest, DigestB);
        await SyncAsync();

        await DescriptorPulls(2);
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e =>
                e.Action == "plugin.repository.synced" && JsonSerializer.Serialize(e.Metadata).Contains($"{Slug}@{Tag}")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_sync_that_adds_no_release_writes_no_row()
    {
        RegistryServes(ValidManifest, DigestA);
        await SyncAsync();

        await SyncAsync();
        await SyncAsync();

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.repository.synced"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_sync_that_finds_only_rejected_tags_writes_no_row()
    {
        RegistryServes(InvalidManifest, DigestA);

        await SyncAsync();

        await auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.repository.synced"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_valid_tag_costs_no_digest_lookup_on_its_first_walk()
    {
        RegistryServes(ValidManifest, DigestA);

        await SyncAsync();

        await ociClient.DidNotReceive().ResolveManifestDigestAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_digest_remembered_is_the_one_pulled_not_the_one_a_lookup_reported_earlier()
    {
        RegistryServes(InvalidManifest, DigestA);
        await SyncAsync();

        ociClient.ResolveManifestDigestAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(DigestB);
        ociClient.GetPluginDescriptorAsync($"{Slug}:{Tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Descriptor(InvalidManifest, DigestC));
        await SyncAsync();
        await SyncAsync();

        await DescriptorPulls(3);
    }

    [Fact]
    public async Task A_rejected_tag_that_moves_to_a_new_digest_and_is_still_invalid_warns_again()
    {
        RegistryServes(InvalidManifest, DigestA);
        await SyncAsync();

        RegistryServes(InvalidManifest, DigestB);
        await SyncAsync();

        ManifestInvalidWarnings.Should().Be(2);
    }

    private static readonly string RetiredManifest = UndeclaredManifest.Replace(
        "\"displayName\"", $"\"signature\": \"{Convert.ToBase64String(new byte[64])}\", \"displayName\"", StringComparison.Ordinal);

    private void RegistryOffers(string newestManifest, params string[] retiredTags) =>
        RegistryTags([("2.1.0", newestManifest), .. retiredTags.Select(tag => (tag, RetiredManifest))]);

    private void RegistryTags(params (string Tag, string Manifest)[] tags)
    {
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(tags.Select(t => t.Tag).ToArray());
        foreach (var (tag, manifest) in tags)
            ociClient.GetPluginDescriptorAsync($"{Slug}:{tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Descriptor(manifest, manifest == RetiredManifest ? DigestB : DigestA));
    }

    private IEnumerable<(LogLevel Level, string Message)> RetiredWarnings => logger.Entries.Where(e =>
        e.Level == LogLevel.Warning && e.Message.Contains("signature_retired", StringComparison.Ordinal));

    [Fact]
    public async Task Old_tags_signed_before_the_sdk_split_do_not_warn_while_the_installed_and_newest_releases_are_valid()
    {
        RegistryOffers(ValidManifest, "2.0.0", "1.1.0");
        db.PluginInstallations.Add(new PluginInstallation(repoId, "matter", "2.1.0", actorId, Now));
        await db.SaveChangesAsync();

        await SyncAsync();

        RetiredWarnings.Should().BeEmpty();
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Debug && e.Message.Contains("2.0.0, 1.1.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_installed_release_signed_before_the_sdk_split_is_named_in_a_warning_apart_from_the_old_tags()
    {
        RegistryOffers(ValidManifest, "2.0.0", "1.1.0");
        db.PluginInstallations.Add(new PluginInstallation(repoId, "matter", "2.0.0", actorId, Now));
        await db.SaveChangesAsync();

        await SyncAsync();

        var warning = RetiredWarnings.Should().ContainSingle().Subject.Message;
        warning.Should().Contain("1 tag(s)").And.Contain("2.0.0").And.NotContain("1.1.0");
    }

    [Fact]
    public async Task A_newest_release_signed_before_the_sdk_split_warns_even_when_nothing_is_installed()
    {
        RegistryOffers(RetiredManifest, "2.0.0");

        await SyncAsync();

        var warning = RetiredWarnings.Should().ContainSingle().Subject.Message;
        warning.Should().Contain("2.1.0").And.NotContain("2.0.0");
    }

    [Fact]
    public async Task A_version_a_grant_holds_as_installed_warns_when_it_is_signed_before_the_sdk_split()
    {
        RegistryOffers(ValidManifest, "2.0.0", "1.1.0");
        db.PluginGrants.Add(new PluginGrant(repoId, "matter", [], [], [], Now, installedVersion: "2.0.0"));
        await db.SaveChangesAsync();

        await SyncAsync();

        RetiredWarnings.Should().ContainSingle().Which.Message.Should().Contain("2.0.0").And.NotContain("1.1.0");
    }

    [Fact]
    public async Task The_target_of_a_pending_update_warns_when_it_is_signed_before_the_sdk_split()
    {
        RegistryOffers(ValidManifest, "2.0.0", "1.1.0");
        var grant = new PluginGrant(repoId, "matter", [], [], [], Now, installedVersion: "2.1.0");
        grant.SetGrantsForUpdate([], [], [], "2.0.0", Now);
        db.PluginGrants.Add(grant);
        await db.SaveChangesAsync();

        await SyncAsync();

        RetiredWarnings.Should().ContainSingle().Which.Message.Should().Contain("2.0.0").And.NotContain("1.1.0");
    }

    [Fact]
    public async Task A_v_prefixed_tag_matches_the_installed_version_written_without_the_prefix()
    {
        RegistryTags(("v2.1.0", ValidManifest), ("v2.0.0", RetiredManifest), ("v1.1.0", RetiredManifest));
        db.PluginInstallations.Add(new PluginInstallation(repoId, "matter", "2.0.0", actorId, Now));
        await db.SaveChangesAsync();

        await SyncAsync();

        RetiredWarnings.Should().ContainSingle().Which.Message.Should().Contain("v2.0.0").And.NotContain("v1.1.0");
    }

    [Fact]
    public async Task A_retired_prerelease_is_not_the_newest_release_while_a_stable_release_exists()
    {
        RegistryTags(("2.1.0", ValidManifest), ("3.0.0-rc.1", RetiredManifest));

        await SyncAsync();

        RetiredWarnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_retired_prerelease_is_the_newest_release_when_the_repository_offers_no_stable_one()
    {
        RegistryTags(("3.0.0-rc.1", RetiredManifest), ("3.0.0-beta.1", RetiredManifest));

        await SyncAsync();

        var warning = RetiredWarnings.Should().ContainSingle().Which.Message;
        warning.Should().Contain("3.0.0-rc.1").And.NotContain("3.0.0-beta.1");
    }

    [Fact]
    public async Task The_newest_release_is_taken_from_the_tags_the_owning_index_offers()
    {
        RegistryTags(("2.1.0", ValidManifest), ("2.0.0", RetiredManifest));
        await OwnByIndexAsync(($"{Slug}:2.0.0", "2.0.0", false));

        await SyncAsync();

        RetiredWarnings.Should().ContainSingle().Which.Message.Should().Contain("2.0.0");
    }

    private const string GitHubSlug = "owner/matter";

    private sealed class GitHubStub(Dictionary<string, string> manifests) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            var body = url.Contains("/releases", StringComparison.Ordinal)
                ? "[" + string.Join(",", manifests.Keys.Select(version =>
                    $"{{\"tag_name\":\"v{version}\",\"assets\":[{{\"name\":\"reeve-plugin.json\",\"url\":\"https://api.github.com/assets/{version}/manifest\"}},{{\"name\":\"Matter.dll\",\"url\":\"https://api.github.com/assets/{version}/dll\"}}]}}")) + "]"
                : manifests.First(entry => url.Contains($"/assets/{entry.Key}/", StringComparison.Ordinal)).Value;
            return Task.FromResult(new System.Net.Http.HttpResponseMessage { Content = new System.Net.Http.StringContent(body) });
        }
    }

    private async Task<List<(LogLevel Level, string Message)>> SyncGitHubAsync(Dictionary<string, string> manifests, string? installedVersion)
    {
        var githubRepoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            githubRepoId, GitHubSlug, "Matter", null, true, PluginRepositoryProvider.GitHub, actorId, DateTimeOffset.UnixEpoch));
        if (installedVersion is not null)
            db.PluginInstallations.Add(new PluginInstallation(githubRepoId, "matter", installedVersion, actorId, Now));
        await db.SaveChangesAsync();
        var factory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        factory.CreateClient("github").Returns(_ => new System.Net.Http.HttpClient(new GitHubStub(manifests)) { BaseAddress = new Uri("https://api.github.com") });

        await CreateService(factory).SyncInternalAsync(githubRepoId, actorId, CancellationToken.None);

        return logger.Entries.Where(e => e.Message.Contains("manifest invalid", StringComparison.Ordinal)).ToList();
    }

    [Fact]
    public async Task A_provider_release_signed_before_the_sdk_split_logs_at_Debug_when_it_is_neither_installed_nor_the_newest()
    {
        var invalid = await SyncGitHubAsync(new() { ["2.1.0"] = ValidManifest, ["1.1.0"] = RetiredManifest }, installedVersion: "2.1.0");

        invalid.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
    }

    [Fact]
    public async Task A_provider_release_signed_before_the_sdk_split_warns_when_it_is_installed()
    {
        var invalid = await SyncGitHubAsync(new() { ["2.1.0"] = ValidManifest, ["1.1.0"] = RetiredManifest }, installedVersion: "1.1.0");

        invalid.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message)>(e => e.Level == LogLevel.Warning && e.Message.Contains("1.1.0"));
    }

    private static string WithDeclaration(string manifestJson, string section) =>
        manifestJson.Replace("\"displayName\"", $"\"declared\": {section}, \"displayName\"", StringComparison.Ordinal);

    [Fact]
    public async Task An_oci_sync_skips_a_tag_whose_declaration_has_a_problem()
    {
        RegistryServes(ValidManifest, DigestA);
        await SyncAsync();
        RegistryServes(WithDeclaration(UndeclaredManifest, """{ "schemaVersion": 1 }"""), DigestB);

        await SyncAsync();

        ManifestInvalidWarnings.Should().Be(1);
        logger.Entries.Single(e => e.Level == LogLevel.Warning && e.Message.Contains("invalid manifest", StringComparison.Ordinal))
            .Message.Should().Contain("invalid_declaration");
        var release = await db.PluginRepositoryReleases.AsNoTracking().SingleAsync(r => r.Version == Tag);
        release.ManifestJson.Should().Be(ValidManifest, "a row synced earlier stays as it was");
    }

    [Fact]
    public async Task An_oci_sync_skips_a_tag_without_a_declaration()
    {
        RegistryServes(ValidManifest, DigestA);
        await SyncAsync();
        RegistryServes(UndeclaredManifest, DigestB);

        await SyncAsync();

        ManifestInvalidWarnings.Should().Be(1);
        logger.Entries.Single(e => e.Level == LogLevel.Warning && e.Message.Contains("invalid manifest", StringComparison.Ordinal))
            .Message.Should().Contain("declaration_missing");
        var release = await db.PluginRepositoryReleases.AsNoTracking().SingleAsync(r => r.Version == Tag);
        release.ManifestJson.Should().Be(ValidManifest, "a row synced earlier stays as it was");
    }

    [Fact]
    public async Task An_oci_sync_skips_a_tag_whose_manifest_is_over_one_mebibyte()
    {
        var padding = new string('p', (int)Reeve.PluginPackaging.PluginManifestLimits.MaxManifestBytes + 1);
        RegistryServes(ValidManifest.Replace("\"displayName\"", $"\"padding\": \"{padding}\", \"displayName\"", StringComparison.Ordinal), DigestA);

        await SyncAsync();

        ManifestInvalidWarnings.Should().Be(1);
        logger.Entries.Single(e => e.Level == LogLevel.Warning && e.Message.Contains("invalid manifest", StringComparison.Ordinal))
            .Message.Should().Contain("manifest_too_large");
        (await db.PluginRepositoryReleases.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_oci_sync_skips_a_tag_whose_config_blob_the_client_stopped_reading_at_the_cap()
    {
        ociClient.GetPluginDescriptorAsync($"{Slug}:{Tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<OciPluginDescriptor>>(_ => throw new OciBlobTooLargeException(Reeve.PluginPackaging.PluginManifestLimits.MaxManifestBytes + 1, Reeve.PluginPackaging.PluginManifestLimits.MaxManifestBytes));

        await SyncAsync();

        ManifestInvalidWarnings.Should().Be(1);
        logger.Entries.Single(e => e.Level == LogLevel.Warning && e.Message.Contains("invalid manifest", StringComparison.Ordinal))
            .Message.Should().Contain("manifest_too_large");
        (await db.PluginRepositoryReleases.AsNoTracking().CountAsync()).Should().Be(0);
    }

    private sealed class CapturingLogger : ILogger<PluginRepositoryService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private PluginRepositoryService CreateService(System.Net.Http.IHttpClientFactory? httpClientFactory = null)
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = httpClientFactory ?? Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            auditWriter,
            Substitute.For<IPluginInstanceManager>(),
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
            Substitute.For<IPluginSensitiveConfigMigrationRunner>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            logger,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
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
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}
