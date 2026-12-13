using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class ResourceIndexMaterializationServiceTests : IDisposable
{
    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private readonly ReeveDbContext db;
    private readonly Guid adminId = Guid.NewGuid();
    private readonly IActivePluginUpdates activeUpdates = Substitute.For<IActivePluginUpdates>();

    public ResourceIndexMaterializationServiceTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        db = new ReeveDbContext(options);
    }

    public void Dispose() => db.Dispose();

    private ResourceIndexMaterializationService Service() => new(
        db,
        new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = ["github.com", "gitlab.com", "raw.githubusercontent.com", "ghcr.io", "gitlab.example.org"],
        })),
        new FixedClock(DateTimeOffset.UnixEpoch),
        activeUpdates,
        NullLogger<ResourceIndexMaterializationService>.Instance, storage);

    private readonly Reeve.Infrastructure.ObjectStorage.IObjectStorageProvider storage =
        Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend());

    private const string GitLabIndexUrl = "https://gitlab.com/acme/index/-/raw/main/index.json";

    private async Task<ResourceIndex> SeedIndexAsync(bool enabled = true, Guid? credentialId = null, string? url = null)
    {
        var index = new ResourceIndex(Guid.NewGuid(), "Reeve Official Index",
            url ?? "https://raw.githubusercontent.com/reeve-iot/reeve-index/main/index.json",
            "main", priority: 100, credentialId: credentialId, createdByUserId: adminId, createdAtUtc: DateTimeOffset.UnixEpoch);
        if (!enabled) index.UpdateSettings(index.Name, index.Priority, credentialId, enabled: false);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();
        return index;
    }

    private void AddEntry(Guid indexId, string type, string id, string? source, string? repo, string? @ref, string? version)
        => db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), indexId, type, id, source, repo, @ref, version,
            digest: "sha256:x", yanked: false, reason: null, fetchedAtUtc: DateTimeOffset.UnixEpoch));

    [Fact]
    public async Task Materializes_oci_plugins_and_collapses_blueprints_by_repo()
    {
        var credId = Guid.NewGuid();
        var index = await SeedIndexAsync(credentialId: credId);
        AddEntry(index.Id, "plugin", "matter", "oci", null, "ghcr.io/reeve-iot/reeve-plugin-matter:1.0.4", "1.0.4");
        AddEntry(index.Id, "plugin", "spotify", "oci", null, "ghcr.io/reeve-iot/reeve-plugin-spotify:1.0.0", "1.0.0");
        AddEntry(index.Id, "blueprint", "motion-night-light", "raw", "https://github.com/acme/blueprints", "main", "1.0.0");
        AddEntry(index.Id, "blueprint", "toggle-power", "raw", "https://github.com/acme/blueprints", "main", "1.0.0");
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        var plugins = await db.PluginRepositories.ToListAsync();
        plugins.Should().HaveCount(2);
        plugins.Should().NotBeEmpty().And.AllSatisfy(p =>
        {
            p.OwnerIndexId.Should().Be(index.Id);
            p.OwnerIndexAdopted.Should().BeFalse();
            p.CredentialId.Should().BeNull("the index credential is scoped to the GitHub hosts and ghcr.io is another authority");
            p.Provider.Should().Be(PluginRepositoryProvider.Oci);
        });
        plugins.Select(p => p.Slug).Should().BeEquivalentTo(
            "ghcr.io/reeve-iot/reeve-plugin-matter",
            "ghcr.io/reeve-iot/reeve-plugin-spotify");

        var blueprints = await db.BlueprintRepositories.ToListAsync();
        blueprints.Should().ContainSingle();
        blueprints[0].Url.Should().Be("https://github.com/acme/blueprints");
        blueprints[0].OwnerIndexId.Should().Be(index.Id);
        blueprints[0].CredentialId.Should().Be(credId);
        blueprints[0].Branch.Should().Be("main");
    }

    [Fact]
    public async Task Duplicate_slug_does_not_abort_pass()
    {
        var index = await SeedIndexAsync();
        AddEntry(index.Id, "plugin", "matter-a", "oci", null, "ghcr.io/reeve-iot/reeve-plugin-matter:1.0.4", "1.0.4");
        AddEntry(index.Id, "plugin", "matter-b", "oci", null, "ghcr.io/reeve-iot/reeve-plugin-matter:1.0.5", "1.0.5");
        await db.SaveChangesAsync();

        var result = await Service().MaterializeAsync(index, default);

        var plugins = await db.PluginRepositories.ToListAsync();
        plugins.Should().ContainSingle("two entries sharing a slug collapse to one repository row");
        plugins[0].Slug.Should().Be("ghcr.io/reeve-iot/reeve-plugin-matter");
        result.PluginRepoIds.Should().ContainSingle();
        result.Warnings.Should().Contain(w => w.Contains("duplicate") && w.Contains("ghcr.io/reeve-iot/reeve-plugin-matter"),
            "the dropped duplicate must be surfaced as a warning rather than silently swallowed");
    }

    [Fact]
    public async Task Warns_loudly_for_advertised_resource_types_not_yet_materialized()
    {
        var index = await SeedIndexAsync();
        AddEntry(index.Id, "theme", "midnight", "raw", "reeve/reeve-themes", "main", "1.0.0");
        AddEntry(index.Id, "blueprint", "toggle-power", "raw", "https://github.com/acme/blueprints", "main", "1.0.0");
        await db.SaveChangesAsync();

        var result = await Service().MaterializeAsync(index, default);

        result.Warnings.Should().Contain(w => w.Contains("theme") && w.Contains("not materialized"),
            "an advertised-but-unsupported resource type must surface a warning rather than being dropped silently");
        (await db.BlueprintRepositories.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Materializes_oci_widget_as_widget_repository()
    {
        var credId = Guid.NewGuid();
        var index = await SeedIndexAsync(credentialId: credId);
        AddEntry(index.Id, "widget", "energy-monitor", "oci", null,
            "ghcr.io/reeve-iot/reeve-widgets/energy-monitor:1.0.0", "1.0.0");
        await db.SaveChangesAsync();

        var result = await Service().MaterializeAsync(index, default);

        var widgets = await db.WidgetRepositories.ToListAsync();
        widgets.Should().ContainSingle();
        widgets[0].Url.Should().Be("ghcr.io/reeve-iot/reeve-widgets/energy-monitor");
        widgets[0].Provider.Should().Be(WidgetRepositoryProvider.Oci);
        widgets[0].OwnerIndexId.Should().Be(index.Id);
        widgets[0].CredentialId.Should().BeNull("the index is served from GitHub and the widget registry is another authority");
        result.WidgetRepoIds.Should().ContainSingle().Which.Should().Be(widgets[0].Id);
    }

    [Theory]
    [InlineData(null, WidgetTrustLevel.Verified)]
    [InlineData("https://indexes.example.org/index.json", WidgetTrustLevel.Community)]
    public async Task A_widget_repository_is_trusted_only_when_the_official_index_materializes_it(string? indexUrl, WidgetTrustLevel expected)
    {
        var index = await SeedIndexAsync(url: indexUrl);
        AddEntry(index.Id, "widget", "energy-monitor", "oci", null,
            "ghcr.io/reeve-iot/reeve-widgets/energy-monitor:1.0.0", "1.0.0");
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        (await db.WidgetRepositories.SingleAsync()).TrustLevel.Should().Be(expected);
    }

    [Fact]
    public async Task A_community_widget_repository_the_official_index_owns_turns_trusted_on_the_next_pass()
    {
        var index = await SeedIndexAsync();
        var owned = new WidgetRepository(Guid.NewGuid(), "Energy Monitor", "ghcr.io/reeve-iot/reeve-widgets/energy-monitor",
            "main", "/", null, enabled: true, WidgetTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch,
            provider: WidgetRepositoryProvider.Oci, ownerIndexId: index.Id);
        db.WidgetRepositories.Add(owned);
        AddEntry(index.Id, "widget", "energy-monitor", "oci", null,
            "ghcr.io/reeve-iot/reeve-widgets/energy-monitor:1.0.0", "1.0.0");
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        (await db.WidgetRepositories.SingleAsync()).TrustLevel.Should().Be(WidgetTrustLevel.Verified);
    }

    [Fact]
    public async Task A_blueprint_repository_the_official_index_creates_is_trusted()
    {
        var index = await SeedIndexAsync();
        AddEntry(index.Id, "blueprint", "toggle-power", "raw", "https://github.com/acme/blueprints", "main", "1.0.0");
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        (await db.BlueprintRepositories.SingleAsync()).TrustLevel.Should().Be(BlueprintTrustLevel.Verified);
    }

    [Fact]
    public async Task An_adopted_repository_keeps_the_trust_its_admin_chose_on_every_pass()
    {
        var index = await SeedIndexAsync();
        var blueprints = new BlueprintRepository(Guid.NewGuid(), "Adopted blueprints",
            "https://github.com/acme/blueprints", "main", "/", null,
            true, BlueprintTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch);
        var widgets = new WidgetRepository(Guid.NewGuid(), "Adopted widgets", "ghcr.io/reeve-iot/reeve-widgets/light-group",
            "main", "/", null, enabled: true, WidgetTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch,
            provider: WidgetRepositoryProvider.Oci);
        db.BlueprintRepositories.Add(blueprints);
        db.WidgetRepositories.Add(widgets);
        AddEntry(index.Id, "blueprint", "toggle-power", "raw", "https://github.com/acme/blueprints", "main", "1.0.0");
        AddEntry(index.Id, "widget", "light-group", "oci", null, $"{widgets.Url}:1.0.0", "1.0.0");
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);
        await Service().MaterializeAsync(index, default);

        var blueprint = await db.BlueprintRepositories.SingleAsync();
        blueprint.OwnerIndexAdopted.Should().BeTrue();
        blueprint.TrustLevel.Should().Be(BlueprintTrustLevel.Community);
        var widget = await db.WidgetRepositories.SingleAsync();
        widget.OwnerIndexAdopted.Should().BeTrue();
        widget.TrustLevel.Should().Be(WidgetTrustLevel.Community);
    }

    [Fact]
    public async Task Duplicate_widget_url_does_not_abort_pass()
    {
        var index = await SeedIndexAsync();
        AddEntry(index.Id, "widget", "energy-a", "oci", null,
            "ghcr.io/reeve-iot/reeve-widgets/energy-monitor:1.0.0", "1.0.0");
        AddEntry(index.Id, "widget", "energy-b", "oci", null,
            "ghcr.io/reeve-iot/reeve-widgets/energy-monitor:1.0.1", "1.0.1");
        await db.SaveChangesAsync();

        var result = await Service().MaterializeAsync(index, default);

        var widgets = await db.WidgetRepositories.ToListAsync();
        widgets.Should().ContainSingle("two widget entries sharing a url collapse to one repository row");
        widgets[0].Url.Should().Be("ghcr.io/reeve-iot/reeve-widgets/energy-monitor");
        result.WidgetRepoIds.Should().ContainSingle();
        result.Warnings.Should().Contain(w => w.Contains("duplicate") && w.Contains("energy-monitor"),
            "the dropped duplicate must be surfaced as a warning rather than silently swallowed");
    }

    [Fact]
    public async Task Slug_dedup_winner_is_deterministic()
    {
        const string sharedRefA = "ghcr.io/reeve-iot/reeve-plugin-matter:1.0.4";
        const string sharedRefB = "ghcr.io/reeve-iot/reeve-plugin-matter:1.0.5";

        async Task<string> WinnerDisplayNameAsync(bool reversed)
        {
            var options = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;
            await using var ctx = new ReeveDbContext(options);
            var index = new ResourceIndex(Guid.NewGuid(), "Reeve Official Index",
                "https://raw.githubusercontent.com/reeve-iot/reeve-index/main/index.json",
                "main", priority: 100, credentialId: null, createdByUserId: adminId, createdAtUtc: DateTimeOffset.UnixEpoch);
            ctx.ResourceIndexes.Add(index);
            var entries = new[]
            {
                new ResourceIndexEntry(Guid.NewGuid(), index.Id, "plugin", "matter-a", "oci", null, sharedRefA, "1.0.4",
                    "sha256:x", yanked: false, reason: null, fetchedAtUtc: DateTimeOffset.UnixEpoch),
                new ResourceIndexEntry(Guid.NewGuid(), index.Id, "plugin", "matter-b", "oci", null, sharedRefB, "1.0.5",
                    "sha256:x", yanked: false, reason: null, fetchedAtUtc: DateTimeOffset.UnixEpoch),
            };
            if (reversed) Array.Reverse(entries);
            ctx.ResourceIndexEntries.AddRange(entries);
            await ctx.SaveChangesAsync();

            var service = new ResourceIndexMaterializationService(ctx,
                new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())),
                new FixedClock(DateTimeOffset.UnixEpoch),
                NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance, Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend()));
            await service.MaterializeAsync(index, default);

            var survivor = await ctx.PluginRepositories.SingleAsync();
            survivor.Slug.Should().Be("ghcr.io/reeve-iot/reeve-plugin-matter");
            return survivor.DisplayName;
        }

        var forwardWinner = await WinnerDisplayNameAsync(reversed: false);
        var reversedWinner = await WinnerDisplayNameAsync(reversed: true);

        reversedWinner.Should().Be(forwardWinner,
            "the slug-dedup winner must be deterministic: the same duplicate set in any order yields the same survivor");
        forwardWinner.Should().Be("matter-a",
            "first-wins after a stable ORDER BY on the natural key resolves to the natural-key-minimal entry");
    }

    [Fact]
    public async Task Rejects_raw_source_for_widgets_with_a_clear_warning()
    {
        var index = await SeedIndexAsync();
        AddEntry(index.Id, "widget", "weather-card", "raw", "reeve/reeve-widgets", "main", "1.0.0");
        await db.SaveChangesAsync();

        var result = await Service().MaterializeAsync(index, default);

        (await db.WidgetRepositories.CountAsync()).Should().Be(0);
        result.Warnings.Should().Contain(w => w.Contains("widget") && w.Contains("unsupported source"),
            "raw is not a valid widget provider (Oci/Release only) and must warn rather than silently drop");
    }

    [Fact]
    public async Task Adopts_preexisting_standalone_widget_repo_instead_of_duplicating()
    {
        var index = await SeedIndexAsync();
        var url = "ghcr.io/reeve-iot/reeve-widgets/light-group";
        var standalone = new WidgetRepository(Guid.NewGuid(), "Light Group", url, "main", "/", null,
            enabled: true, WidgetTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch,
            provider: WidgetRepositoryProvider.Oci);
        db.WidgetRepositories.Add(standalone);
        AddEntry(index.Id, "widget", "light-group", "oci", null, $"{url}:1.0.0", "1.0.0");
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        var widgets = await db.WidgetRepositories.ToListAsync();
        widgets.Should().ContainSingle("the standalone repo is adopted, not duplicated");
        widgets[0].Id.Should().Be(standalone.Id);
        widgets[0].OwnerIndexId.Should().Be(index.Id);
        widgets[0].OwnerIndexAdopted.Should().BeTrue();
    }

    [Fact]
    public async Task Reaps_index_created_widget_when_no_longer_advertised()
    {
        var index = await SeedIndexAsync();
        AddEntry(index.Id, "widget", "media-remote", "oci", null,
            "ghcr.io/reeve-iot/reeve-widgets/media-remote:1.0.0", "1.0.0");
        await db.SaveChangesAsync();
        await Service().MaterializeAsync(index, default);
        (await db.WidgetRepositories.CountAsync()).Should().Be(1);

        db.ResourceIndexEntries.RemoveRange(db.ResourceIndexEntries);
        await db.SaveChangesAsync();
        await Service().MaterializeAsync(index, default);

        (await db.WidgetRepositories.CountAsync()).Should().Be(0, "an index-created widget repo is deleted when the index stops advertising it");
    }

    [Fact]
    public async Task Adopts_preexisting_standalone_repo_instead_of_duplicating()
    {
        var index = await SeedIndexAsync();
        var standalone = new BlueprintRepository(Guid.NewGuid(), "Reeve Official Blueprints",
            "https://github.com/acme/blueprints", "main", "/", null,
            enabled: true, BlueprintTrustLevel.Verified, adminId, DateTimeOffset.UnixEpoch);
        db.BlueprintRepositories.Add(standalone);
        AddEntry(index.Id, "blueprint", "toggle-power", "raw", "https://github.com/acme/blueprints", "main", "1.0.0");
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        var blueprints = await db.BlueprintRepositories.ToListAsync();
        blueprints.Should().ContainSingle("the index adopts the existing row rather than creating a duplicate");
        blueprints[0].Id.Should().Be(standalone.Id);
        blueprints[0].OwnerIndexId.Should().Be(index.Id);
        blueprints[0].OwnerIndexAdopted.Should().BeTrue();
    }

    [Fact]
    public async Task Reap_deletes_created_rows_but_releases_adopted_rows()
    {
        var index = await SeedIndexAsync();
        var adopted = new BlueprintRepository(Guid.NewGuid(), "Adopted",
            "https://github.com/acme/blueprints", "main", "/", null,
            true, BlueprintTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch);
        db.BlueprintRepositories.Add(adopted);
        AddEntry(index.Id, "blueprint", "toggle-power", "raw", "https://github.com/acme/blueprints", "main", "1.0.0");
        AddEntry(index.Id, "plugin", "matter", "oci", null, "ghcr.io/reeve-iot/reeve-plugin-matter:1.0.4", "1.0.4");
        await db.SaveChangesAsync();
        await Service().MaterializeAsync(index, default);

        db.ResourceIndexEntries.RemoveRange(await db.ResourceIndexEntries.ToListAsync());
        await db.SaveChangesAsync();
        await Service().MaterializeAsync(index, default);

        (await db.PluginRepositories.CountAsync()).Should().Be(0);
        var bp = await db.BlueprintRepositories.SingleAsync();
        bp.Id.Should().Be(adopted.Id);
        bp.OwnerIndexId.Should().BeNull();
        bp.OwnerIndexAdopted.Should().BeFalse();
    }

    [Theory]
    [InlineData("blueprint", "raw", "https://gitlab.com", true, false)]
    [InlineData("blueprint", "raw", "http://gitlab.com/acme/blueprints", true, false)]
    [InlineData("blueprint", "raw", "https://gitlab.com/acme/blueprints", true, true)]
    [InlineData("blueprint", "raw", "https://gitlab.com", false, false)]
    [InlineData("widget", "release", "https://gitlab.com", true, false)]
    [InlineData("widget", "release", "https://gitlab.com/acme/widgets", true, true)]
    [InlineData("widget", "release", "https://gitlab.com", false, false)]
    public async Task A_credentialed_index_materializes_every_repository_but_withholds_a_credential_its_url_cannot_carry(
        string type, string source, string repo, bool withCredential, bool carriesCredential)
    {
        var credentialId = withCredential ? Guid.NewGuid() : (Guid?)null;
        var index = await SeedIndexAsync(credentialId: credentialId, url: GitLabIndexUrl);
        AddEntry(index.Id, type, "entry", source, repo, "main", "1.0.0");
        await db.SaveChangesAsync();

        var result = await Service().MaterializeAsync(index, default);

        var stored = type == "blueprint"
            ? (await db.BlueprintRepositories.SingleAsync()).CredentialId
            : (await db.WidgetRepositories.SingleAsync()).CredentialId;
        stored.Should().Be(carriesCredential ? credentialId : null);
        result.Warnings.Any(w => w.Contains(RepositoryAuthorization.UnscopedCredentialDetail)).Should().Be(withCredential && !carriesCredential);
    }

    [Theory]
    [InlineData("blueprint")]
    [InlineData("widget")]
    public async Task An_existing_repository_whose_url_cannot_carry_the_index_credential_keeps_its_installations(string type)
    {
        var credentialId = Guid.NewGuid();
        var index = await SeedIndexAsync(credentialId: credentialId);
        const string url = "http://gitlab.com/acme/resources";
        var repoId = Guid.NewGuid();
        if (type == "blueprint")
        {
            db.BlueprintRepositories.Add(new BlueprintRepository(repoId, "bp", url, "main", "/", null, true,
                BlueprintTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch, credentialId: credentialId, ownerIndexId: index.Id));
            db.BlueprintInstallations.Add(new BlueprintInstallation(Guid.NewGuid(), Guid.NewGuid(), repoId, "bp.one", "1.0.0", null,
                DateTimeOffset.UnixEpoch, adminId));
        }
        else
        {
            db.WidgetRepositories.Add(new WidgetRepository(repoId, "w", url, "main", "/", null, true,
                WidgetTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch, credentialId: credentialId,
                provider: WidgetRepositoryProvider.Release, ownerIndexId: index.Id));
            db.WidgetInstallations.Add(new WidgetInstallation(Guid.NewGuid(), repoId, "w.one", "1.0.0", null,
                DateTimeOffset.UnixEpoch, adminId));
        }
        AddEntry(index.Id, type, "entry", type == "blueprint" ? "raw" : "release", url, "main", "1.0.0");
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        if (type == "blueprint")
        {
            (await db.BlueprintRepositories.SingleAsync(r => r.Id == repoId)).CredentialId.Should().BeNull();
            (await db.BlueprintInstallations.CountAsync(i => i.RepositoryId == repoId)).Should().Be(1);
        }
        else
        {
            (await db.WidgetRepositories.SingleAsync(r => r.Id == repoId)).CredentialId.Should().BeNull();
            (await db.WidgetInstallations.CountAsync(i => i.RepositoryId == repoId)).Should().Be(1);
        }
    }

    [Theory]
    [InlineData("https://gitlab.com/api/v4/projects/acme%2Findex/repository/files/index.json/raw?ref=main", false)]
    [InlineData("https://raw.githubusercontent.com/acme/index/main/index.json", true)]
    public async Task A_github_plugin_inherits_the_index_credential_only_from_an_index_served_from_github(string indexUrl, bool inherited)
    {
        var credId = Guid.NewGuid();
        var index = new ResourceIndex(Guid.NewGuid(), "Acme", indexUrl, "main", priority: 100, credentialId: credId,
            createdByUserId: adminId, createdAtUtc: DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        AddEntry(index.Id, "plugin", "foo", "github-release", "acme/reeve-plugin-foo", null, "1.0.0");
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);
        var materialized = (await db.PluginRepositories.SingleAsync()).CredentialId;
        await Service().PropagateIndexSettingsAsync(index, default);

        materialized.Should().Be(inherited ? credId : (Guid?)null);
        (await db.PluginRepositories.SingleAsync()).CredentialId.Should().Be(inherited ? credId : (Guid?)null);
    }

    [Fact]
    public async Task Propagating_an_index_credential_withholds_it_from_a_repository_that_cannot_carry_it()
    {
        var index = await SeedIndexAsync(url: GitLabIndexUrl);
        var scoped = new BlueprintRepository(Guid.NewGuid(), "scoped", "https://gitlab.com/acme/blueprints", "main", "/", null, true,
            BlueprintTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch, ownerIndexId: index.Id);
        var bare = new BlueprintRepository(Guid.NewGuid(), "bare", "https://gitlab.com", "main", "/", null, true,
            BlueprintTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch, ownerIndexId: index.Id);
        var plainWidget = new WidgetRepository(Guid.NewGuid(), "plain", "http://gitlab.com/acme/widgets", "main", "/", null, true,
            WidgetTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch, provider: WidgetRepositoryProvider.Release, ownerIndexId: index.Id);
        var elsewhere = new BlueprintRepository(Guid.NewGuid(), "elsewhere", "https://gitlab.example.org/acme/blueprints", "main", "/", null, true,
            BlueprintTrustLevel.Community, adminId, DateTimeOffset.UnixEpoch, ownerIndexId: index.Id);
        db.BlueprintRepositories.AddRange(scoped, bare, elsewhere);
        db.WidgetRepositories.Add(plainWidget);
        var credentialId = Guid.NewGuid();
        index.UpdateSettings(index.Name, index.Priority, credentialId, enabled: true);
        await db.SaveChangesAsync();

        await Service().PropagateIndexSettingsAsync(index, default);

        scoped.CredentialId.Should().Be(credentialId);
        bare.CredentialId.Should().BeNull();
        plainWidget.CredentialId.Should().BeNull();
        elsewhere.CredentialId.Should().BeNull();
    }

    [Theory]
    [InlineData("https://gitlab.com/acme/plugin", true)]
    [InlineData("https://gitlab.example.org/acme/plugin", false)]
    [InlineData("https://gitlab.com:8443/acme/plugin", false)]
    public async Task A_child_inherits_the_index_credential_only_on_the_index_authority(string repo, bool inherited)
    {
        var credentialId = Guid.NewGuid();
        var index = await SeedIndexAsync(credentialId: credentialId, url: GitLabIndexUrl);
        AddEntry(index.Id, "blueprint", "entry", "raw", repo, "main", "1.0.0");
        await db.SaveChangesAsync();

        var result = await Service().MaterializeAsync(index, default);

        (await db.BlueprintRepositories.SingleAsync()).CredentialId.Should().Be(inherited ? credentialId : null);
        result.Warnings.Any(w => w.Contains(repo, StringComparison.Ordinal)).Should().Be(!inherited);
    }

    [Fact]
    public async Task Skips_entries_on_disallowed_host()
    {
        var index = await SeedIndexAsync();
        AddEntry(index.Id, "plugin", "evil", "oci", null, "evil.example:5000/x/y:1.0.0", "1.0.0");
        await db.SaveChangesAsync();

        var result = await Service().MaterializeAsync(index, default);

        (await db.PluginRepositories.CountAsync()).Should().Be(0);
        result.Warnings.Should().Contain(w => w.Contains("allowlist"));
    }

    [Fact]
    public async Task PropagateEnabled_disables_owned_repos_when_index_disabled()
    {
        var index = await SeedIndexAsync(enabled: true);
        AddEntry(index.Id, "plugin", "matter", "oci", null, "ghcr.io/reeve-iot/reeve-plugin-matter:1.0.4", "1.0.4");
        await db.SaveChangesAsync();
        await Service().MaterializeAsync(index, default);
        (await db.PluginRepositories.SingleAsync()).IsEnabled.Should().BeTrue();

        index.UpdateSettings(index.Name, index.Priority, null, enabled: false);
        await db.SaveChangesAsync();
        await Service().PropagateIndexSettingsAsync(index, default);

        (await db.PluginRepositories.SingleAsync()).IsEnabled.Should().BeFalse();
    }

    private async Task<(ResourceIndex Index, PluginRepository Repository)> SeedIndexWithOnePluginAsync()
    {
        var index = await SeedIndexAsync();
        AddEntry(index.Id, "plugin", "matter", "oci", null, "ghcr.io/reeve-iot/reeve-plugin-matter:1.0.4", "1.0.4");
        await db.SaveChangesAsync();
        await Service().MaterializeAsync(index, default);
        return (index, await db.PluginRepositories.SingleAsync());
    }

    private ResourceIndexService IndexService() => new(
        db, hostPolicy: null!, syncService: null!, materialization: Service(), auditWriter: Substitute.For<IAuditWriter>(),
        ssrfGuard: null!, blockedEgressRecorder: null!, clock: new FixedClock(DateTimeOffset.UnixEpoch), indexesConfig: new IndexesConfigFromRows(db),
        managedRows: new ManagedIndexRows(db, new IndexesConfigFromRows(db), Service(), new FixedClock(DateTimeOffset.UnixEpoch)));

    [Fact]
    public async Task Deleting_an_index_whose_repository_an_active_update_names_is_refused()
    {
        var (index, repository) = await SeedIndexWithOnePluginAsync();
        var intentId = Guid.NewGuid();
        activeUpdates.ForRepositoryAsync(repository.Id, Arg.Any<CancellationToken>()).Returns(intentId);

        var delete = () => IndexService().DeleteIndexAsync(adminId, index.Id);

        var refusal = (await delete.Should().ThrowAsync<PluginUpdateInProgressException>()).Which;
        refusal.IntentId.Should().Be(intentId);
        refusal.Message.Should().Contain(repository.Id.ToString()).And.Contain(intentId.ToString());
        db.ChangeTracker.Clear();
        (await db.ResourceIndexes.AnyAsync(i => i.Id == index.Id)).Should().BeTrue();
        (await db.PluginRepositories.SingleAsync()).OwnerIndexId.Should().Be(index.Id);
    }

    [Fact]
    public async Task Deleting_an_index_whose_repositories_no_update_names_deletes_them()
    {
        var (index, _) = await SeedIndexWithOnePluginAsync();

        await IndexService().DeleteIndexAsync(adminId, index.Id);

        (await db.ResourceIndexes.AnyAsync()).Should().BeFalse();
        (await db.PluginRepositories.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_index_sync_that_reaps_a_repository_audits_the_auto_update_subscription_it_retires()
    {
        var (index, repository) = await SeedIndexWithOnePluginAsync();
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "matter", repository.Id, "1.0.4", PluginAutoUpdateMode.FollowLatestPatch, DateTimeOffset.UnixEpoch));
        db.ResourceIndexEntries.RemoveRange(await db.ResourceIndexEntries.ToListAsync());
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        (await db.PluginRepositories.AnyAsync()).Should().BeFalse();
        (await db.AuditEntries.SingleAsync(e => e.EventType == "plugin.autoupdate.unsubscribed"))
            .MetadataJson.Should().Contain(RetiredAutoUpdateSubscriptions.RepositoryRemovedReason).And.Contain(repository.Slug);
    }

    [Fact]
    public async Task An_index_sync_keeps_a_dropped_repository_an_active_update_names()
    {
        var (index, repository) = await SeedIndexWithOnePluginAsync();
        activeUpdates.ForRepositoryAsync(repository.Id, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        db.ResourceIndexEntries.RemoveRange(await db.ResourceIndexEntries.ToListAsync());
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        var kept = await db.PluginRepositories.SingleAsync();
        kept.Id.Should().Be(repository.Id);
        kept.OwnerIndexId.Should().Be(index.Id, "it stays owned, so a sync after the update still reaps it");

        activeUpdates.ForRepositoryAsync(repository.Id, Arg.Any<CancellationToken>()).Returns((Guid?)null);
        await Service().MaterializeAsync(index, default);

        (await db.PluginRepositories.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_yanked_entry_without_a_source_keeps_the_repository_the_index_created_for_it()
    {
        var index = await SeedIndexAsync();
        AddEntry(index.Id, "plugin", "matter", "oci", null, "ghcr.io/reeve-iot/reeve-plugin-matter:1.0.4", "1.0.4");
        await db.SaveChangesAsync();
        await Service().MaterializeAsync(index, default);
        var repoId = (await db.PluginRepositories.SingleAsync()).Id;

        db.ResourceIndexEntries.RemoveRange(await db.ResourceIndexEntries.ToListAsync());
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), index.Id, "plugin", "matter", null, null, null, "1.0.4",
            digest: null, yanked: true, reason: "CVE", fetchedAtUtc: DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var result = await Service().MaterializeAsync(index, default);

        (await db.PluginRepositories.SingleAsync()).Id.Should().Be(repoId);
        result.PluginRepoIds.Should().Contain(repoId, "the kept repository is synced so its releases carry the yank");
        result.Warnings.Should().BeEmpty("a yanked entry may omit its source");
    }
}
