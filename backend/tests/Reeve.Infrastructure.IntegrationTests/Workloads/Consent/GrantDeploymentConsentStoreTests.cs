using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Testing;

using Reeve.Workloads.Domain.Network;
namespace Reeve.Infrastructure.IntegrationTests.Workloads.Consent;

[Collection("InfrastructureIntegration")]
public sealed class GrantDeploymentConsentStoreTests : IDisposable
{
    private const string ModuleId = "reeve.spotify";
    private const string WorkloadId = "camera";
    private static readonly DateTimeOffset At = new(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid SourceId = new("11111111-1111-1111-1111-111111111111");

    private readonly ReeveDbContext db = TestDbContextFactory.Create(Guid.NewGuid().ToString("n"));

    public void Dispose() => db.Dispose();

    private GrantDeploymentConsentStore Store()
        => Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db);

    private static PluginGrant NewGrant(Guid sourceId, string moduleId = ModuleId) =>
        new(
            repositoryId: sourceId,
            pluginTypeId: moduleId,
            grantedCodes: new[] { PluginPermissions.WorkloadsDeploy },
            grantedDeviceTypes: Array.Empty<string>(),
            grantedHosts: Array.Empty<string>(),
            createdAtUtc: At);

    private PluginGrant Saved(Guid sourceId, string moduleId = ModuleId)
    {
        var grant = NewGrant(sourceId, moduleId);
        db.PluginGrants.Add(grant);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return grant;
    }

    private static ConsentedDeploymentProfile Profile(WorkloadKind kind = WorkloadKind.Service) =>
        new(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            [WorkloadId] = new() { Kind = kind },
        });

    [Fact]
    public async Task A_recorded_profile_reads_back()
    {
        Saved(SourceId);

        (await Store().SetProfileAsync(SourceId, ModuleId, Profile(), At, CancellationToken.None))
            .Should().BeTrue();
        await db.SaveChangesAsync();

        var read = await Store().GetProfileAsync(SourceId, ModuleId, CancellationToken.None);

        read!.Workloads.Should().ContainKey(WorkloadId);
    }

    [Fact]
    public async Task Consent_lands_on_a_grant_added_but_not_yet_saved()
    {
        db.PluginGrants.Add(NewGrant(SourceId));

        var recorded = await Store().SetProfileAsync(SourceId, ModuleId, Profile(), At, CancellationToken.None);
        await db.SaveChangesAsync();

        recorded.Should().BeTrue();
        (await Store().GetProfileAsync(SourceId, ModuleId, CancellationToken.None))!
            .Workloads.Should().ContainKey(WorkloadId);
    }

    [Fact]
    public async Task A_read_sees_a_write_the_same_transaction_has_not_saved_yet()
    {
        Saved(SourceId);
        await Store().SetProfileAsync(SourceId, ModuleId, Profile(WorkloadKind.PerNode), At, CancellationToken.None);

        var read = await Store().GetProfileAsync(SourceId, ModuleId, CancellationToken.None);

        read!.Workloads[WorkloadId].Kind.Should().Be(WorkloadKind.PerNode);
    }

    [Fact]
    public async Task A_read_does_not_start_tracking_a_grant_nobody_tracked()
    {
        Saved(SourceId);

        await Store().GetProfileAsync(SourceId, ModuleId, CancellationToken.None);

        db.ChangeTracker.Entries<PluginGrant>().Should().BeEmpty();
    }

    [Fact]
    public async Task A_write_is_staged_and_never_saved_by_the_store()
    {
        db.PluginGrants.Add(new PluginGrant(
            repositoryId: SourceId,
            pluginTypeId: ModuleId,
            grantedCodes: new[] { PluginPermissions.WorkloadsDeploy },
            grantedDeviceTypes: Array.Empty<string>(),
            grantedHosts: Array.Empty<string>(),
            createdAtUtc: At));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Store().SetProfileAsync(SourceId, ModuleId, Profile(), At, CancellationToken.None);

        db.ChangeTracker.Entries<PluginGrant>()
            .Should().ContainSingle().Which.State.Should().Be(EntityState.Modified,
                "the write is staged on the tracked entity — without this the assertion below passes trivially.");
        db.ChangeTracker.Clear();
        (await db.PluginGrants.FirstAsync()).ConsentedProfile.Should().BeNull(
            "nothing reached the database, because saving is the caller's decision and its transaction's.");
    }

    [Fact]
    public async Task A_module_id_in_another_case_names_no_grant()
    {
        Saved(SourceId);

        (await Store().SetProfileAsync(SourceId, "Reeve.Spotify", Profile(), At, CancellationToken.None))
            .Should().BeFalse();
        (await Store().GetEffectiveGrantAsync("Reeve.Spotify", CancellationToken.None)).Should().BeNull();
        (await Store().SetProfileAsync(SourceId, ModuleId, Profile(), At, CancellationToken.None))
            .Should().BeTrue();
    }

    [Fact]
    public async Task A_write_with_no_row_to_land_on_reports_that_it_recorded_nothing()
    {
        Saved(SourceId);

        var recorded = await Store().SetProfileAsync(
            Guid.NewGuid(), ModuleId, Profile(), At, CancellationToken.None);

        recorded.Should().BeFalse();
        (await Store().GetProfileAsync(SourceId, ModuleId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Another_sources_grant_is_not_the_one_read()
    {
        Saved(SourceId);
        var other = Guid.NewGuid();
        Saved(other);
        await Store().SetProfileAsync(other, ModuleId, Profile(), At, CancellationToken.None);
        await db.SaveChangesAsync();

        (await Store().GetProfileAsync(SourceId, ModuleId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Widening_with_no_grant_to_record_on_reports_nothing_recorded()
    {
        (await Store().WidenProfileAsync(SourceId, ModuleId, Required(("camera", Service())), At, default)).Should().BeFalse();
    }

    [Fact]
    public async Task Widening_with_nothing_recorded_records_every_requirement()
    {
        Saved(SourceId);

        (await Store().WidenProfileAsync(SourceId, ModuleId, Required(("camera", Service()), ("bridge", Privileged())), At, default))
            .Should().BeTrue();
        await db.SaveChangesAsync();

        var workloads = (await Store().GetProfileAsync(SourceId, ModuleId, default))!.Workloads;
        workloads.Keys.Should().BeEquivalentTo("camera", "bridge");
        workloads["bridge"].Privileged.Should().BeTrue();
    }

    [Fact]
    public async Task Widening_keeps_the_wider_consent_a_narrower_requirement_is_covered_by()
    {
        SavedWith(Required(("camera", Privileged()), ("bridge", Service())));

        await Store().WidenProfileAsync(
            SourceId, ModuleId, Required(("camera", Service()), ("bridge", Privileged()), ("added", Service())), At.AddHours(1), default);
        await db.SaveChangesAsync();

        var grant = await db.PluginGrants.AsNoTracking().SingleAsync();
        grant.ConsentedProfile!.Workloads["camera"].Privileged.Should().BeTrue("a narrower update keeps the consent it was given");
        grant.ConsentedProfile.Workloads["bridge"].Privileged.Should().BeTrue("an uncovered workload takes what it now requires");
        grant.ConsentedProfile.Workloads.Should().ContainKey("added");
        grant.UpdatedAtUtc.Should().Be(At.AddHours(1));
    }

    [Fact]
    public async Task Widening_that_is_already_covered_writes_nothing_and_keeps_workloads_it_was_not_asked_about()
    {
        SavedWith(Required(("camera", Privileged()), ("other", Service())));

        (await Store().WidenProfileAsync(SourceId, ModuleId, Required(("camera", Service())), At.AddHours(1), default))
            .Should().BeTrue();

        db.ChangeTracker.Entries<PluginGrant>().Should().NotBeEmpty().And.OnlyContain(e => e.State == EntityState.Unchanged);
        await db.SaveChangesAsync();
        var grant = await db.PluginGrants.AsNoTracking().SingleAsync();
        grant.UpdatedAtUtc.Should().Be(At);
        grant.ConsentedProfile!.Workloads.Keys.Should().BeEquivalentTo("camera", "other");
    }

    [Fact]
    public async Task Widening_requires_the_requirements()
    {
        var act = () => Store().WidenProfileAsync(SourceId, ModuleId, null!, At, default);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task Removing_clears_consent_on_every_sources_grant_and_keeps_the_rows()
    {
        var other = Guid.NewGuid();
        SavedWith(Required(("camera", Service())), SourceId);
        SavedWith(Required(("camera", Service())), other);
        var unsaved = NewGrant(Guid.NewGuid());
        unsaved.SetConsentedProfile(Profile(), At);
        db.PluginGrants.Add(unsaved);
        SavedWith(Required(("camera", Service())), Guid.NewGuid(), moduleId: "reeve.other");

        await Store().RemoveAsync(ModuleId, default);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var grants = await db.PluginGrants.AsNoTracking().ToListAsync();
        grants.Should().HaveCount(4);
        grants.Where(g => g.PluginTypeId == ModuleId).Should().NotBeEmpty().And.OnlyContain(g => g.ConsentedProfile == null);
        grants.Single(g => g.PluginTypeId == "reeve.other").ConsentedProfile.Should().NotBeNull();
    }

    [Theory]
    [InlineData("Reeve.Spotify")]
    [InlineData(" reeve.spotify ")]
    public async Task Removing_under_another_spelling_clears_nothing(string moduleId)
    {
        SavedWith(Required(("camera", Service())));

        await Store().RemoveAsync(moduleId, default);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await db.PluginGrants.AsNoTracking().SingleAsync()).ConsentedProfile.Should().NotBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Removing_a_blank_module_touches_nothing(string moduleId)
    {
        SavedWith(Required(("camera", Service())));

        await Store().RemoveAsync(moduleId, default);

        db.ChangeTracker.Entries<PluginGrant>().Should().BeEmpty();
    }

    [Fact]
    public async Task A_grant_pending_deletion_takes_no_consent()
    {
        var grant = Saved(SourceId);
        db.PluginGrants.Remove(await db.PluginGrants.SingleAsync());

        (await Store().SetProfileAsync(SourceId, ModuleId, Profile(), At, default)).Should().BeFalse();
        (await Store().GetProfileAsync(SourceId, ModuleId, default)).Should().BeNull();
        grant.Should().NotBeNull();
    }

    [Fact]
    public async Task A_grant_without_the_deploy_code_takes_no_consent()
    {
        db.PluginGrants.Add(new PluginGrant(SourceId, ModuleId, [], [], [], At));
        db.SaveChanges();
        db.ChangeTracker.Clear();

        (await Store().SetProfileAsync(SourceId, ModuleId, Profile(), At, default)).Should().BeFalse();
    }

    [Fact]
    public async Task An_empty_source_or_blank_module_reads_and_writes_nothing()
    {
        Saved(SourceId);

        (await Store().SetProfileAsync(Guid.Empty, ModuleId, Profile(), At, default)).Should().BeFalse();
        (await Store().SetProfileAsync(SourceId, " ", Profile(), At, default)).Should().BeFalse();
    }

    [Fact]
    public async Task The_effective_grant_is_the_installed_one_that_still_permits_deployment()
    {
        var revoked = new PluginGrant(Guid.NewGuid(), ModuleId, [], [], [], At.AddDays(2), installedVersion: "3.0.0");
        var uninstalled = new PluginGrant(Guid.NewGuid(), ModuleId, [PluginPermissions.WorkloadsDeploy], [], [], At.AddDays(1));
        var installed = new PluginGrant(SourceId, ModuleId, [PluginPermissions.WorkloadsDeploy], [], [], At, installedVersion: "1.0.0");
        db.PluginGrants.AddRange(revoked, uninstalled, installed);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var effective = await Store().GetEffectiveGrantAsync(ModuleId, default);

        effective!.Id.Should().Be(installed.Id);
        db.ChangeTracker.Entries<PluginGrant>().Should().BeEmpty("a read leaves nothing tracked");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("reeve.unknown")]
    public async Task No_effective_grant_is_found_for_a_blank_or_unknown_module(string moduleId)
    {
        Saved(SourceId);

        (await Store().GetEffectiveGrantAsync(moduleId, default)).Should().BeNull();
    }

    [Fact]
    public async Task No_effective_grant_is_left_once_every_grant_lost_the_deploy_code()
    {
        db.PluginGrants.Add(new PluginGrant(SourceId, ModuleId, [], [], [], At));
        db.SaveChanges();

        (await Store().GetEffectiveGrantAsync(ModuleId, default)).Should().BeNull();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Backend_rest_is_consented_only_by_the_flag_on_the_workloads_own_entry(bool flag, bool expected)
    {
        SavedWith(Required((WorkloadId, Service() with { CallsBackendRest = flag }), ("other", Service() with { CallsBackendRest = !flag })));

        (await Store().ConsentsToBackendRestAsync(Instance(WorkloadId), default)).Should().Be(expected);
    }

    [Fact]
    public async Task Backend_rest_is_denied_without_an_entry_for_the_workload()
    {
        SavedWith(Required(("other", Service() with { CallsBackendRest = true })));

        (await Store().ConsentsToBackendRestAsync(Instance(WorkloadId), default)).Should().BeFalse();
    }

    [Fact]
    public async Task Backend_rest_is_denied_without_a_grant_or_a_profile()
    {
        (await Store().ConsentsToBackendRestAsync(Instance(WorkloadId), default)).Should().BeFalse();
        Saved(SourceId);
        (await Store().ConsentsToBackendRestAsync(Instance(WorkloadId), default)).Should().BeFalse();
    }

    [Fact]
    public async Task Backend_rest_needs_a_store_and_an_instance()
    {
        var noStore = () => DeploymentConsentReads.ConsentsToBackendRestAsync(null!, Instance(WorkloadId), default);
        var noInstance = () => Store().ConsentsToBackendRestAsync(null!, default);

        await noStore.Should().ThrowAsync<ArgumentNullException>();
        await noInstance.Should().ThrowAsync<ArgumentNullException>();
    }

    private async Task<int> RecordCountAsync()
        => await db.PluginGrants.AsNoTracking().CountAsync(g => g.ConsentedProfile != null);

    private async Task InstalledAsync(Guid sourceId, string moduleId = ModuleId)
    {
        db.PluginGrants.Add(NewGrant(sourceId, moduleId));
        await db.SaveAllAsync();
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task A_recorded_profile_survives_the_database()
    {
        await InstalledAsync(SourceId);

        (await Store().SetProfileAsync(SourceId, ModuleId, Profile(), At, CancellationToken.None))
            .Should().BeTrue();
        await db.SaveAllAsync();
        db.ChangeTracker.Clear();

        (await Store().GetProfileAsync(SourceId, ModuleId, CancellationToken.None))!
            .Workloads.Should().ContainKey(WorkloadId);
    }

    [Fact]
    public async Task Two_writes_in_one_transaction_land_on_one_record()
    {
        await InstalledAsync(SourceId);

        await Store().SetProfileAsync(SourceId, ModuleId, Profile(), At, CancellationToken.None);
        await Store().RecordAttachmentNamesAsync(
            SourceId, ModuleId,
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [WorkloadId] = ["cam-vlan"] },
            At, CancellationToken.None);
        await db.SaveAllAsync();
        db.ChangeTracker.Clear();

        var profile = (await Store().GetProfileAsync(SourceId, ModuleId, CancellationToken.None))!;
        profile.Workloads.Should().ContainKey(WorkloadId);
        profile.AttachmentNames[WorkloadId].Should().Equal("cam-vlan");
        (await RecordCountAsync()).Should().Be(1,
            "one record, not two — reading back both writes does not say they landed on the same one.");
    }

    [Fact]
    public async Task A_profile_reads_back_under_its_module_id_only()
    {
        await InstalledAsync(SourceId);

        await Store().SetProfileAsync(SourceId, ModuleId, Profile(), At, CancellationToken.None);
        await db.SaveAllAsync();
        db.ChangeTracker.Clear();

        (await Store().GetProfileAsync(SourceId, ModuleId, CancellationToken.None))!
            .Workloads.Should().ContainKey(WorkloadId);
        (await Store().GetProfileAsync(SourceId, "Reeve.Spotify", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task What_is_removed_is_not_read_back()
    {
        await InstalledAsync(SourceId);
        await Store().SetProfileAsync(SourceId, ModuleId, Profile(), At, CancellationToken.None);
        await db.SaveAllAsync();
        db.ChangeTracker.Clear();

        await Store().RemoveAsync(ModuleId, CancellationToken.None);
        await db.SaveAllAsync();
        db.ChangeTracker.Clear();

        (await Store().GetProfileAsync(SourceId, ModuleId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_write_for_no_source_at_all_records_nothing()
    {
        await InstalledAsync(SourceId);

        (await Store().SetProfileAsync(Guid.Empty, ModuleId, Profile(), At, CancellationToken.None))
            .Should().BeFalse();
        db.ChangeTracker.Entries()
            .Should().NotContain(e => e.State == EntityState.Added || e.State == EntityState.Modified);
    }

    [Fact]
    public async Task A_write_for_a_module_that_was_never_installed_records_nothing()
    {
        await InstalledAsync(SourceId);

        (await Store().SetProfileAsync(SourceId, "reeve.neverinstalled", Profile(), At, CancellationToken.None))
            .Should().BeFalse();
        db.ChangeTracker.Entries()
            .Should().NotContain(e => e.State == EntityState.Added || e.State == EntityState.Modified,
                "asserted on PENDING state: a query would answer zero whether or not anything was staged.");
    }

    private static WorkloadPrivilegeRequirements Service() => new() { Kind = WorkloadKind.Service };

    private static WorkloadPrivilegeRequirements Privileged() => Service() with { Privileged = true };

    private static Dictionary<string, WorkloadPrivilegeRequirements> Required(
        params (string WorkloadId, WorkloadPrivilegeRequirements Requirements)[] entries)
        => entries.ToDictionary(e => e.WorkloadId, e => e.Requirements, StringComparer.Ordinal);

    private void SavedWith(
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> workloads,
        Guid? sourceId = null,
        string moduleId = ModuleId)
    {
        var grant = NewGrant(sourceId ?? SourceId, moduleId);
        grant.SetConsentedProfile(new ConsentedDeploymentProfile(workloads), At);
        db.PluginGrants.Add(grant);
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    private static Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance Instance(string workloadId)
        => Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), ModuleId, workloadId, At);
}
