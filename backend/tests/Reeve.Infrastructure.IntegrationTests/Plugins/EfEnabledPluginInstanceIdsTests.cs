using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class EfEnabledPluginInstanceIdsTests
{
    private const string TypeId = "acme.sink";
    private static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Only_the_enabled_rows_of_the_type_are_read()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var enabledA = Instance(db, TypeId, enabled: true);
        var enabledB = Instance(db, TypeId, enabled: true);
        Instance(db, TypeId, enabled: false);
        Instance(db, "other.type", enabled: true);
        await db.SaveChangesAsync();

        var ids = await Read(db, TypeId);

        ids.Should().BeEquivalentTo([enabledA.Id, enabledB.Id]);
    }

    [Fact]
    public async Task A_row_a_failed_delete_left_Deleting_is_not_read()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var free = Instance(db, TypeId, enabled: true);
        var deleting = Instance(db, TypeId, enabled: true);
        await db.SaveChangesAsync();
        await PluginInstanceDeletingRows.MarkDeletingAsync(db, deleting.Id, Now, "teardown faulted");

        (await Read(db, TypeId)).Should().Equal(free.Id);
    }

    [Fact]
    public async Task A_disabled_row_is_not_read_even_when_it_is_the_only_one()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Instance(db, TypeId, enabled: false);
        await db.SaveChangesAsync();

        (await Read(db, TypeId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Type_ids_match_trimmed_and_case_blind_on_both_sides()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var padded = Instance(db, "com.example.native", enabled: true);
        var exact = Instance(db, "com.example.native", enabled: true);
        var disabled = Instance(db, "com.example.native", enabled: false);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"""UPDATE integration.plugin_instances SET "PluginTypeId" = ' Com.Example.Native ' WHERE "Id" IN ({padded.Id}, {disabled.Id})""");

        (await Read(db, "com.example.native")).Should().BeEquivalentTo([padded.Id, exact.Id]);
        (await Read(db, "  COM.EXAMPLE.NATIVE ")).Should().BeEquivalentTo([padded.Id, exact.Id]);
    }

    [Fact]
    public async Task A_type_with_no_rows_reads_as_empty()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        (await db.PluginInstances.AsNoTracking().AnyAsync(i => i.PluginTypeId == "system" && i.IsEnabled)).Should().BeTrue();

        (await Read(db, TypeId)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_empty_table_reads_as_empty()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await db.PluginInstances.ExecuteDeleteAsync();

        (await Read(db, "system")).Should().BeEmpty();
    }

    private static Task<IReadOnlyList<Guid>> Read(ReeveDbContext db, string pluginTypeId) =>
        new EfEnabledPluginInstanceIds(ScopeFactoryForTests.Handing(db))
            .ReadAsync(pluginTypeId, CancellationToken.None);

    private static PluginInstance Instance(ReeveDbContext db, string typeId, bool enabled)
    {
        var instance = new PluginInstance(Guid.NewGuid(), typeId, typeId, enabled, Now);
        db.PluginInstances.Add(instance);
        return instance;
    }
}
