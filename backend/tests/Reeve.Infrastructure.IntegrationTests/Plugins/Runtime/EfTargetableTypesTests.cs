using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class EfTargetableTypesTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Only_an_installed_type_that_also_has_an_instance_is_targetable()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Installed(db, "zwave");
        Instance(db, "zwave", enabled: true);
        Installed(db, "hue");
        Instance(db, "hue", enabled: false);
        Installed(db, "installed-without-instances");
        Instance(db, "instances-without-installation", enabled: true);
        await db.SaveChangesAsync();

        var targetable = await new EfTargetableTypes(ScopeFactoryForTests.Handing(db)).ReadAsync(CancellationToken.None);

        targetable.Should().BeEquivalentTo(["zwave", "hue"]);
    }

    [Fact]
    public async Task Types_match_trimmed_and_case_blind_across_the_two_tables()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var installation = Installed(db, "com.example.native");
        var instance = Instance(db, "com.example.native", enabled: true);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"""UPDATE integration.plugin_installations SET "PluginTypeId" = ' Com.Example.Native ' WHERE "Id" = {installation.Id}""");
        await db.Database.ExecuteSqlAsync(
            $"""UPDATE integration.plugin_instances SET "PluginTypeId" = 'COM.EXAMPLE.NATIVE  ' WHERE "Id" = {instance.Id}""");

        var targetable = await new EfTargetableTypes(ScopeFactoryForTests.Handing(db)).ReadAsync(CancellationToken.None);

        targetable.Should().ContainSingle().Which.Should().Be("Com.Example.Native");
        targetable.Contains("com.example.native").Should().BeTrue();
    }

    [Fact]
    public async Task The_seeded_system_instance_has_no_installation_and_is_not_targetable()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        (await db.PluginInstances.AsNoTracking().AnyAsync(i => i.PluginTypeId == "system")).Should().BeTrue();

        var targetable = await new EfTargetableTypes(ScopeFactoryForTests.Handing(db)).ReadAsync(CancellationToken.None);

        targetable.Should().BeEmpty();
    }

    private static PluginInstallation Installed(ReeveDbContext db, string typeId)
    {
        var installation = new PluginInstallation(Guid.NewGuid(), typeId, "1.0.0", Guid.NewGuid(), Now);
        db.PluginInstallations.Add(installation);
        return installation;
    }

    private static PluginInstance Instance(ReeveDbContext db, string typeId, bool enabled)
    {
        var instance = new PluginInstance(Guid.NewGuid(), typeId, typeId, enabled, Now);
        db.PluginInstances.Add(instance);
        return instance;
    }
}
