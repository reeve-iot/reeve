using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginTypeIdCanonicalFormTests
{
    private const string TypeId = "acme-agent";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Boot_passes_a_database_whose_plugin_type_ids_are_canonical()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        SeedPlugin(db, Guid.NewGuid());
        await db.SaveChangesAsync();
        SeedWorkload(db, TypeId);
        await db.Workloads().SaveChangesAsync();

        var check = () => PluginTypeIdStartupCheck.RunAsync(db, db.Workloads(), CancellationToken.None);

        await check.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Boot_refuses_a_database_holding_a_non_canonical_plugin_type_id_and_names_where_it_is()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (installation, instance) = SeedPlugin(db, Guid.NewGuid());
        db.Entry(installation).Property(row => row.PluginTypeId).CurrentValue = "Acme-Agent";
        db.Entry(instance).Property(row => row.PluginTypeId).CurrentValue = " acme-agent";
        await db.SaveChangesAsync();

        var check = () => PluginTypeIdStartupCheck.RunAsync(db, db.Workloads(), CancellationToken.None);

        var refusal = (await check.Should().ThrowAsync<InvalidOperationException>()).Which;
        refusal.Message.Should().Contain("integration.plugin_installations 'Acme-Agent'")
            .And.Contain("integration.plugin_instances ' acme-agent'")
            .And.Contain("uninstall these plugin types")
            .And.NotContain("Rows that only refer");
    }

    [Fact]
    public async Task Boot_refuses_a_grant_that_names_an_installed_plugin_in_another_case_and_asks_for_a_rewrite_only()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        SeedPlugin(db, Guid.NewGuid());
        var stray = new PluginGrant(Guid.NewGuid(), TypeId, [], [], [], Now);
        db.PluginGrants.Add(stray);
        db.Entry(stray).Property(row => row.PluginTypeId).CurrentValue = "ACME-Agent";
        await db.SaveChangesAsync();

        var check = () => PluginTypeIdStartupCheck.RunAsync(db, db.Workloads(), CancellationToken.None);

        var refusal = (await check.Should().ThrowAsync<InvalidOperationException>()).Which;
        refusal.Message.Should().Contain("integration.plugin_grants 'ACME-Agent'")
            .And.Contain("Rewrite each value to the lower-case id")
            .And.NotContain("uninstall these plugin types");
    }

    [Fact]
    public async Task Boot_refuses_a_workload_of_a_plugin_whose_type_id_is_not_canonical()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        SeedWorkload(db, "Acme-Agent");
        await db.Workloads().SaveChangesAsync();

        var check = () => PluginTypeIdStartupCheck.RunAsync(db, db.Workloads(), CancellationToken.None);

        var refusal = (await check.Should().ThrowAsync<InvalidOperationException>()).Which;
        refusal.Message.Should().Contain("workload_modules 'Acme-Agent'")
            .And.Contain("workload_instances 'Acme-Agent'")
            .And.Contain("Do not rewrite these values")
            .And.Contain("Rewrite each value to the lower-case id");
    }

    [Fact]
    public async Task The_install_lock_path_finds_the_oldest_instance_by_its_canonical_id_only()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (_, instance) = SeedPlugin(db, Guid.NewGuid());
        await db.SaveChangesAsync();

        (await PluginInstallLocks.OldestInstanceAsync(db, TypeId, CancellationToken.None))!.Id.Should().Be(instance.Id);
        (await PluginInstallLocks.OldestInstanceAsync(db, "Acme-Agent", CancellationToken.None)).Should().BeNull();
        PluginInstallLocks.UpdateStartLockKey(TypeId).Should().Be("plugin-update-start:acme-agent");
    }

    [Fact]
    public async Task Another_source_of_the_type_is_found_and_retired_by_its_canonical_id_only()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var installedFrom = Guid.NewGuid();
        var otherSource = Guid.NewGuid();
        SeedPlugin(db, installedFrom);
        db.PluginInstallations.Add(new PluginInstallation(otherSource, "acme-agent-two", "1.0.0", Guid.NewGuid(), Now));
        await db.SaveChangesAsync();

        (await PluginInstallationWriter.HoldsOtherSourceAsync(db, otherSource, TypeId, CancellationToken.None)).Should().BeTrue();
        (await PluginInstallationWriter.HoldsOtherSourceAsync(db, otherSource, "ACME-AGENT", CancellationToken.None)).Should().BeFalse();

        await PluginInstallationWriter.RetireOtherSourcesAsync(db, otherSource, TypeId, CancellationToken.None);
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();
        (await db.PluginInstallations.AsNoTracking().Select(row => row.PluginTypeId).ToListAsync())
            .Should().Equal("acme-agent-two");
        (await db.PluginGrants.AsNoTracking().CountAsync()).Should().Be(0);
    }

    private static void SeedWorkload(ReeveDbContext db, string groupId)
    {
        db.Workloads().WorkloadGroups.Add(WorkloadGroup.Record(groupId, Guid.NewGuid().ToString(), "1.0.0", Now));
        db.Workloads().WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), groupId, "agent", Now));
    }

    private static (PluginInstallation Installation, PluginInstance Instance) SeedPlugin(ReeveDbContext db, Guid repositoryId)
    {
        var installation = new PluginInstallation(repositoryId, TypeId, "1.0.0", Guid.NewGuid(), Now);
        var instance = new PluginInstance(Guid.NewGuid(), TypeId, "Kitchen agent", true, Now);
        db.PluginInstallations.Add(installation);
        db.PluginInstances.Add(instance);
        db.PluginGrants.Add(new PluginGrant(repositoryId, TypeId, ["devices.read"], [], [], Now));
        return (installation, instance);
    }
}
