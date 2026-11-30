using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class ManagedIndexRowsTests : IDisposable
{
    private static readonly Guid Creator = Guid.NewGuid();

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    public void Dispose() => db.Dispose();

    private ManagedIndexRows Rows(IFeatureConfig<IndexesConfig> indexes) => new(
        db, indexes,
        new ResourceIndexMaterializationService(
            db, new RepositoryHostPolicy(Microsoft.Extensions.Options.Options.Create(new RepositoryHostPolicyOptions())), new FixedClock(),
            Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance, Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend())),
        new FixedClock());

    private async Task<ResourceIndex> SeedRowAsync(string name, string url, Guid? id = null)
    {
        var row = new ResourceIndex(id ?? Guid.NewGuid(), name, url, "main", 0, null, Creator, DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private PluginRepository SeedPluginRepository(Guid? ownerIndexId, bool enabled = true)
    {
        var repo = new PluginRepository(Guid.NewGuid(), $"registry.example.org/reeve/{Guid.NewGuid():N}", "Plugin", null, enabled,
            PluginRepositoryProvider.Oci, Creator, DateTimeOffset.UnixEpoch, null, ownerIndexId);
        db.PluginRepositories.Add(repo);
        db.SaveChanges();
        return repo;
    }

    [Fact]
    public async Task A_declared_index_gets_a_row_under_its_derived_id_and_a_second_pass_changes_nothing()
    {
        var declared = DeclaredIndexes.Index("acme");
        var rows = Rows(new DeclaredIndexes(declared));

        await rows.EnsureAsync(Creator, default);
        await rows.EnsureAsync(Creator, default);

        var row = await db.ResourceIndexes.AsNoTracking().SingleAsync();
        row.Id.Should().Be(ManagedIndexIdentity.RowId("acme"));
        (row.Name, row.Url, row.Branch, row.Enabled).Should().Be((declared.Name, declared.Url, "main", true));
    }

    [Fact]
    public async Task A_declared_change_reaches_the_row_but_never_its_sync_state_or_its_entries()
    {
        var id = ManagedIndexIdentity.RowId("acme");
        var row = await SeedRowAsync("Old", "https://github.com/acme/old.json", id);
        row.MarkSyncSuccess("\"etag\"", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), id, "plugin", "matter", "oci", null, "registry.example.org/reeve/matter:1.0.0", "1.0.0", null, false, null, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var changed = DeclaredIndexes.Index("acme") with { Name = "Renamed", Priority = 7, Enabled = false };

        await Rows(new DeclaredIndexes(changed)).EnsureAsync(Creator, default);

        var stored = await db.ResourceIndexes.AsNoTracking().SingleAsync();
        (stored.Name, stored.Priority, stored.Enabled, stored.Url).Should().Be(("Renamed", 7, false, changed.Url));
        stored.ETag.Should().Be("\"etag\"");
        stored.LastSyncedAtUtc.Should().NotBeNull();
        (await db.ResourceIndexEntries.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_row_no_declaration_names_is_left_in_place_and_its_repositories_are_disabled()
    {
        var undeclared = await SeedRowAsync("Stored", "https://github.com/stored/index.json");
        var owned = SeedPluginRepository(undeclared.Id);

        await Rows(new DeclaredIndexes(DeclaredIndexes.Index("acme"))).EnsureAsync(Creator, default);

        (await db.ResourceIndexes.AsNoTracking().CountAsync()).Should().Be(2);
        (await db.ResourceIndexes.AsNoTracking().SingleAsync(r => r.Id == undeclared.Id)).Enabled.Should().BeTrue("the row itself is not rewritten");
        (await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == owned.Id)).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task The_repositories_of_a_row_with_a_declared_indexs_url_move_to_the_declared_index()
    {
        var declared = DeclaredIndexes.Index("official");
        var seeded = await SeedRowAsync("Reeve Official Index", declared.Url);
        var owned = SeedPluginRepository(seeded.Id);

        await Rows(new DeclaredIndexes(declared)).EnsureAsync(Creator, default);

        var moved = await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == owned.Id);
        moved.OwnerIndexId.Should().Be(declared.Id);
        moved.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task A_manual_sync_upserts_only_the_declared_row_and_leaves_the_sweep_to_the_owned_job()
    {
        var declared = DeclaredIndexes.Index("official");
        var seeded = await SeedRowAsync("Reeve Official Index", declared.Url);
        var ownedBySeeded = SeedPluginRepository(seeded.Id);
        var other = await SeedRowAsync("Stored", "https://github.com/stored/index.json");
        var ownedByOther = SeedPluginRepository(other.Id);

        await Rows(new DeclaredIndexes(declared)).EnsureRowAsync(declared.Id, Creator, default);

        (await db.ResourceIndexes.AsNoTracking().AnyAsync(r => r.Id == declared.Id)).Should().BeTrue();
        (await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == ownedBySeeded.Id)).OwnerIndexId.Should().Be(seeded.Id, "no hand-over outside the owned job");
        (await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == ownedByOther.Id)).IsEnabled.Should().BeTrue("no disabling outside the owned job");
    }

    [Fact]
    public async Task A_manual_sync_of_an_index_the_declaration_does_not_name_creates_nothing()
    {
        await Rows(new DeclaredIndexes(DeclaredIndexes.Index("acme"))).EnsureRowAsync(Guid.NewGuid(), Creator, default);

        (await db.ResourceIndexes.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task While_the_indexes_come_from_the_database_the_pass_changes_nothing()
    {
        var stored = await SeedRowAsync("Stored", "https://github.com/stored/index.json");
        var owned = SeedPluginRepository(stored.Id);
        var databaseMode = Substitute.For<IFeatureConfig<IndexesConfig>>();

        await Rows(databaseMode).EnsureAsync(Creator, default);

        (await db.ResourceIndexes.AsNoTracking().CountAsync()).Should().Be(1);
        (await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == owned.Id)).IsEnabled.Should().BeTrue();
    }

    private BlueprintRepository SeedBlueprintRepository(Guid? ownerIndexId, bool enabled = true)
    {
        var repo = new BlueprintRepository(Guid.NewGuid(), "Blueprints", $"https://github.com/acme/{Guid.NewGuid():N}", "main", "/", null,
            enabled, BlueprintTrustLevel.Community, Creator, DateTimeOffset.UnixEpoch, ownerIndexId: ownerIndexId);
        db.BlueprintRepositories.Add(repo);
        db.SaveChanges();
        return repo;
    }

    private WidgetRepository SeedWidgetRepository(Guid? ownerIndexId, bool enabled = true)
    {
        var repo = new WidgetRepository(Guid.NewGuid(), "Widgets", $"https://github.com/acme/{Guid.NewGuid():N}", "main", "/", null,
            enabled, WidgetTrustLevel.Community, Creator, DateTimeOffset.UnixEpoch, ownerIndexId: ownerIndexId);
        db.WidgetRepositories.Add(repo);
        db.SaveChanges();
        return repo;
    }

    private async Task<(Guid? Owner, bool Enabled)[]> StateAsync(PluginRepository plugin, BlueprintRepository blueprint, WidgetRepository widget)
    {
        var p = await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == plugin.Id);
        var b = await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == blueprint.Id);
        var w = await db.WidgetRepositories.AsNoTracking().SingleAsync(r => r.Id == widget.Id);
        return [(p.OwnerIndexId, p.IsEnabled), (b.OwnerIndexId, b.Enabled), (w.OwnerIndexId, w.Enabled)];
    }

    [Fact]
    public async Task The_plugin_blueprint_and_widget_repositories_of_a_replaced_row_move_to_the_declared_index_and_no_others_do()
    {
        var declared = DeclaredIndexes.Index("official");
        var replaced = await SeedRowAsync("Reeve Official Index", declared.Url);
        var bystander = await SeedRowAsync("Stored", "https://github.com/stored/index.json");
        var moving = (SeedPluginRepository(replaced.Id), SeedBlueprintRepository(replaced.Id), SeedWidgetRepository(replaced.Id));
        var staying = (SeedPluginRepository(bystander.Id), SeedBlueprintRepository(bystander.Id), SeedWidgetRepository(bystander.Id));

        await Rows(new DeclaredIndexes(declared)).EnsureAsync(Creator, default);

        (await StateAsync(moving.Item1, moving.Item2, moving.Item3)).Should().NotBeEmpty().And.OnlyContain(state => state.Owner == declared.Id && state.Enabled);
        (await StateAsync(staying.Item1, staying.Item2, staying.Item3)).Should().NotBeEmpty().And.OnlyContain(state => state.Owner == bystander.Id && !state.Enabled);
    }

    [Fact]
    public async Task Every_kind_of_repository_of_an_undeclared_row_is_disabled_even_when_no_index_is_declared_and_other_repositories_are_left_alone()
    {
        var undeclared = await SeedRowAsync("Stored", "https://github.com/stored/index.json");
        var owned = (SeedPluginRepository(undeclared.Id), SeedBlueprintRepository(undeclared.Id), SeedWidgetRepository(undeclared.Id));
        var manual = (SeedPluginRepository(null), SeedBlueprintRepository(null), SeedWidgetRepository(null));

        await Rows(new DeclaredIndexes()).EnsureAsync(Creator, default);

        (await StateAsync(owned.Item1, owned.Item2, owned.Item3)).Should().NotBeEmpty().And.OnlyContain(state => !state.Enabled);
        (await StateAsync(manual.Item1, manual.Item2, manual.Item3)).Should().NotBeEmpty().And.OnlyContain(state => state.Owner == null && state.Enabled);
    }

    [Fact]
    public async Task Indexes_that_are_not_declared_by_the_deployment_have_no_declared_row()
    {
        var declared = DeclaredIndexes.Index("acme");
        var databaseMode = Substitute.For<IFeatureConfig<IndexesConfig>>();
        databaseMode.IsManaged.Returns(false);
        databaseMode.TryGet().Returns(new IndexesConfig([declared]));
        var rows = Rows(databaseMode);

        rows.Declared(declared.Id).Should().BeNull();
        await rows.EnsureRowAsync(declared.Id, Creator, default);
        (await db.ResourceIndexes.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public void A_declared_index_is_found_by_its_row_id_and_another_id_finds_nothing()
    {
        var rows = Rows(new DeclaredIndexes(DeclaredIndexes.Index("acme"), DeclaredIndexes.Index("globex")));

        rows.Declared(ManagedIndexIdentity.RowId("globex"))!.Key.Should().Be("globex");
        rows.Declared(Guid.NewGuid()).Should().BeNull();
    }
}
