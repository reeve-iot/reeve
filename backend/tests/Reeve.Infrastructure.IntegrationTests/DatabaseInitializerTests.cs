using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NSubstitute;
using Reeve.Application.Secrets;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using ReeveWorkflow.Core.Model;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class DatabaseInitializerTests
{
    [Fact]
    public async Task InitializeAsync_creates_bootstrap_administrator_with_required_password_change()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_creates_bootstrap_administrator_with_required_password_change), ensureCreated: false);
        var passwordHasher = new Pbkdf2PasswordHasher();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var initializer = CreateInitializer(dbContext, passwordHasher, clock);

        await initializer.InitializeAsync();

        var user = dbContext.Users.Single(entity => entity.NormalizedUserName == User.NormalizeUserName("admin"));
        var credential = dbContext.LocalCredentials.Single(entity => entity.UserId == user.Id);
        var roleAssignment = dbContext.UserRoles.Single(entity => entity.UserId == user.Id && entity.RoleId == SeedIds.AdministratorRoleId);

        user.IsBuiltInAdministrator.Should().BeTrue();
        credential.MustChangePassword.Should().BeTrue();
        credential.IsBootstrapCredential.Should().BeTrue();
        passwordHasher.VerifyPassword("ChangeMeNow!123", credential.PasswordHash).Should().BeTrue();
        roleAssignment.AssignedAtUtc.Should().Be(clock.UtcNow);
    }

    [Fact]
    public async Task A_first_boot_on_an_empty_database_runs_no_command_that_fails()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_first_boot_on_an_empty_database_runs_no_command_that_fails), ensureCreated: false);
        await using var workloads = Reeve.Workloads.Testing.WorkloadsTestContext.Unmigrated(dbContext);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow), workloads: workloads);
        using var failures = new CommandErrorProbe(new NpgsqlConnectionStringBuilder(dbContext.Database.GetConnectionString()).Database!);

        await initializer.InitializeAsync();

        failures.CommandTexts.Should().BeEmpty();
        var probe = () => dbContext.Database.ExecuteSqlRawAsync("SELECT 1 FROM public.table_that_does_not_exist");
        await probe.Should().ThrowAsync<PostgresException>();
        failures.CommandTexts.Should().ContainSingle().Which.Should().Contain("table_that_does_not_exist");
    }

    [Fact]
    public async Task InitializeAsync_refreshes_existing_permission_descriptions_idempotently_without_changing_display_names()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_refreshes_existing_permission_descriptions_idempotently_without_changing_display_names), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();

        var permission = await dbContext.Permissions.SingleAsync(p => p.Code == PermissionCodes.IntegrationsRead);
        dbContext.Entry(permission).Property(p => p.Description).CurrentValue = "Old permission description.";
        dbContext.Entry(permission).Property(p => p.DisplayName).CurrentValue = "Operator label";
        await dbContext.SaveChangesAsync();

        await initializer.InitializeAsync();

        permission.Description.Should().Be("Allows browsing the plugin marketplace (read-only). Installing still requires Manage integrations.");
        permission.DisplayName.Should().Be("Operator label", "startup refreshes descriptions only");
        var refreshedDescription = permission.Description;

        await initializer.InitializeAsync();

        permission.Description.Should().Be(refreshedDescription, "repeating initialization is idempotent");
        permission.DisplayName.Should().Be("Operator label");
    }

    [Fact]
    public async Task InitializeAsync_does_not_duplicate_existing_bootstrap_administrator()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_does_not_duplicate_existing_bootstrap_administrator), ensureCreated: false);
        var passwordHasher = new Pbkdf2PasswordHasher();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var initializer = CreateInitializer(dbContext, passwordHasher, clock);

        await initializer.InitializeAsync();
        await initializer.InitializeAsync();

        dbContext.Users.Should().ContainSingle(entity => entity.NormalizedUserName == User.NormalizeUserName("admin"));
        dbContext.LocalCredentials.Should().ContainSingle();
        dbContext.UserRoles.Should().ContainSingle(entity => entity.RoleId == SeedIds.AdministratorRoleId);
    }

    [Fact]
    public async Task InitializeAsync_adds_missing_bootstrap_credential_and_role_to_existing_user()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_adds_missing_bootstrap_credential_and_role_to_existing_user), ensureCreated: false);
        var passwordHasher = new Pbkdf2PasswordHasher();
        var clock = new TestClock(DateTimeOffset.UtcNow);

        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);

        var user = new User(Guid.NewGuid(), "admin", "Admin", "admin@example.com", UserStatus.Active, true);
        dbContext.Users.Add(user);
        await dbContext.SaveChangesAsync();

        var initializer = CreateInitializer(dbContext, passwordHasher, clock);
        await initializer.InitializeAsync();

        dbContext.LocalCredentials.Should().ContainSingle(entity => entity.UserId == user.Id);
        dbContext.UserRoles.Should().ContainSingle(entity => entity.UserId == user.Id && entity.RoleId == SeedIds.AdministratorRoleId);
    }

    [Fact]
    public async Task InitializeAsync_leaves_a_bootstrap_administrator_the_operator_disabled_disabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_leaves_a_bootstrap_administrator_the_operator_disabled_disabled), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));
        await initializer.InitializeAsync();

        var adminId = await dbContext.Users.Where(entity => entity.IsBuiltInAdministrator).Select(entity => entity.Id).SingleAsync();
        await dbContext.Users.Where(entity => entity.Id == adminId).ExecuteUpdateAsync(setters => setters.SetProperty(entity => entity.Status, UserStatus.Disabled));
        dbContext.ChangeTracker.Clear();

        await initializer.InitializeAsync();

        (await dbContext.Users.AsNoTracking().SingleAsync(entity => entity.Id == adminId)).Status.Should().Be(UserStatus.Disabled);
        dbContext.AuditEntries.Should().NotContain(entry => entry.EventType == "auth.bootstrap_admin.restored");
    }

    [Fact]
    public async Task InitializeAsync_does_not_adopt_an_ordinary_account_that_has_the_configured_name()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_does_not_adopt_an_ordinary_account_that_has_the_configured_name), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        var ordinary = new User(Guid.NewGuid(), "admin", "Not the admin", "someone@example.com", UserStatus.Active, false);
        dbContext.Users.Add(ordinary);
        await dbContext.SaveChangesAsync();

        await CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow)).InitializeAsync();

        dbContext.LocalCredentials.Should().NotContain(entity => entity.UserId == ordinary.Id);
        dbContext.UserRoles.Should().NotContain(entity => entity.UserId == ordinary.Id && entity.RoleId == SeedIds.AdministratorRoleId);
        dbContext.Users.Should().NotContain(entity => entity.IsBuiltInAdministrator);
    }

    [Fact]
    public async Task InitializeAsync_writes_no_restore_entry_for_a_bootstrap_administrator_already_usable()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_writes_no_restore_entry_for_a_bootstrap_administrator_already_usable), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();
        await initializer.InitializeAsync();

        dbContext.AuditEntries.Should().NotContain(entry => entry.EventType == "auth.bootstrap_admin.restored");
    }

    [Fact]
    public async Task InitializeAsync_seeds_the_permanent_system_plugin_instance_and_not_the_virtual_plugin_on_a_fresh_database()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_seeds_the_permanent_system_plugin_instance_and_not_the_virtual_plugin_on_a_fresh_database), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(p => p.PluginTypeId == "virtual-devices"))
            .Should().BeFalse("virtual-devices is external and installed on demand, not seeded on a fresh install");

        var system = await dbContext.PluginInstances.AsNoTracking().SingleAsync(p => p.Id == SeedIds.SystemPluginInstanceId);
        system.PluginTypeId.Should().Be("system");
        system.DisplayName.Should().Be("System");
        system.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task InitializeAsync_reseeds_the_permanent_system_plugin_instance_if_it_was_removed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_reseeds_the_permanent_system_plugin_instance_if_it_was_removed), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(p => p.Id == SeedIds.SystemPluginInstanceId)).Should().BeTrue();

        var instance = await dbContext.PluginInstances.SingleAsync(p => p.Id == SeedIds.SystemPluginInstanceId);
        dbContext.PluginInstances.Remove(instance);
        await dbContext.SaveChangesAsync();

        await initializer.InitializeAsync();

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(p => p.Id == SeedIds.SystemPluginInstanceId))
            .Should().BeTrue("the permanent System plugin instance must never disappear across restarts");
    }

    [Fact]
    public async Task InitializeAsync_seeds_official_blueprint_repository_and_index_enabled_by_default()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_seeds_official_blueprint_repository_and_index_enabled_by_default), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();

        var repo = await dbContext.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Url.Contains("reeve-blueprints"));
        repo.Enabled.Should().BeTrue("the official blueprint catalogue ships enabled by default");

        var index = await dbContext.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Url.Contains("reeve-index"));
        index.Enabled.Should().BeTrue("the official resource index ships enabled by default");
    }

    [Fact]
    public async Task A_deleted_official_blueprint_repository_and_index_stay_deleted_at_the_next_start()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_deleted_official_blueprint_repository_and_index_stay_deleted_at_the_next_start), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();
        dbContext.BlueprintRepositories.Remove(await dbContext.BlueprintRepositories.SingleAsync(r => r.Url.Contains("reeve-blueprints")));
        dbContext.ResourceIndexes.Remove(await dbContext.ResourceIndexes.SingleAsync(i => i.Url.Contains("reeve-index")));
        await dbContext.SaveChangesAsync();

        await initializer.InitializeAsync();

        (await dbContext.BlueprintRepositories.AsNoTracking().AnyAsync()).Should().BeFalse();
        (await dbContext.ResourceIndexes.AsNoTracking().AnyAsync()).Should().BeFalse();
        (await dbContext.WidgetRepositories.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task InitializeAsync_does_not_clobber_a_real_credential_on_the_official_index()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_does_not_clobber_a_real_credential_on_the_official_index), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();
        var adminChosenCredential = Guid.NewGuid();
        var seeded = await dbContext.ResourceIndexes.SingleAsync(i => i.Url.Contains("reeve-index"));
        seeded.UpdateSettings(seeded.Name, seeded.Priority, adminChosenCredential, seeded.Enabled);
        await dbContext.SaveChangesAsync();

        await initializer.InitializeAsync();

        var reloaded = await dbContext.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Url.Contains("reeve-index"));
        reloaded.CredentialId.Should().Be(adminChosenCredential,
            "a credential an admin deliberately attached is preserved");
    }

    [Fact]
    public async Task InitializeAsync_enables_index_owned_repositories_to_match_their_enabled_index()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_enables_index_owned_repositories_to_match_their_enabled_index), ensureCreated: false);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), clock);

        await initializer.InitializeAsync();
        var adminId = (await dbContext.Users.AsNoTracking()
            .SingleAsync(u => u.NormalizedUserName == User.NormalizeUserName("admin"))).Id;

        var index = new ResourceIndex(Guid.NewGuid(), "Custom Index",
            "https://example.com/custom/index.json", "main", priority: 50, credentialId: null, adminId, clock.UtcNow);
        dbContext.ResourceIndexes.Add(index);
        var blueprintRepo = new BlueprintRepository(Guid.NewGuid(), "Owned Blueprints",
            "https://example.com/owned-blueprints", "main", "/", null, enabled: false,
            BlueprintTrustLevel.Community, adminId, clock.UtcNow, credentialId: null, ownerIndexId: index.Id);
        dbContext.BlueprintRepositories.Add(blueprintRepo);
        var pluginRepo = new PluginRepository(Guid.NewGuid(), "example.com/owned-plugin", "Owned Plugin",
            null, isEnabled: false, PluginRepositoryProvider.GitHub, adminId, clock.UtcNow,
            credentialId: null, ownerIndexId: index.Id);
        dbContext.PluginRepositories.Add(pluginRepo);
        var widgetRepo = new WidgetRepository(Guid.NewGuid(), "Owned Widget", "registry.example.com/owned-widget",
            "main", "/", null, enabled: false, WidgetTrustLevel.Community, adminId, clock.UtcNow,
            provider: WidgetRepositoryProvider.Oci, ownerIndexId: index.Id);
        dbContext.WidgetRepositories.Add(widgetRepo);
        await dbContext.SaveChangesAsync();

        await initializer.InitializeAsync();

        (await dbContext.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == blueprintRepo.Id))
            .Enabled.Should().BeTrue("an enabled index must enable the blueprint repositories it owns");
        (await dbContext.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == pluginRepo.Id))
            .IsEnabled.Should().BeTrue("an enabled index must enable the plugin repositories it owns");
        (await dbContext.WidgetRepositories.AsNoTracking().SingleAsync(r => r.Id == widgetRepo.Id))
            .Enabled.Should().BeTrue("an enabled index must enable the widget repositories it owns");
    }

    [Fact]
    public async Task InitializeAsync_disables_index_owned_repositories_to_match_their_disabled_index()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_disables_index_owned_repositories_to_match_their_disabled_index), ensureCreated: false);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), clock);

        await initializer.InitializeAsync();
        var adminId = (await dbContext.Users.AsNoTracking()
            .SingleAsync(u => u.NormalizedUserName == User.NormalizeUserName("admin"))).Id;

        var index = new ResourceIndex(Guid.NewGuid(), "Disabled Index",
            "https://example.com/disabled/index.json", "main", priority: 50, credentialId: null, adminId, clock.UtcNow);
        index.UpdateSettings(index.Name, index.Priority, null, enabled: false);
        dbContext.ResourceIndexes.Add(index);
        var blueprintRepo = new BlueprintRepository(Guid.NewGuid(), "Owned Blueprints",
            "https://example.com/owned-blueprints-d", "main", "/", null, enabled: true,
            BlueprintTrustLevel.Community, adminId, clock.UtcNow, credentialId: null, ownerIndexId: index.Id);
        dbContext.BlueprintRepositories.Add(blueprintRepo);
        var pluginRepo = new PluginRepository(Guid.NewGuid(), "example.com/owned-plugin-d", "Owned Plugin",
            null, isEnabled: true, PluginRepositoryProvider.GitHub, adminId, clock.UtcNow,
            credentialId: null, ownerIndexId: index.Id);
        dbContext.PluginRepositories.Add(pluginRepo);
        var widgetRepo = new WidgetRepository(Guid.NewGuid(), "Owned Widget", "registry.example.com/owned-widget-d",
            "main", "/", null, enabled: true, WidgetTrustLevel.Community, adminId, clock.UtcNow,
            provider: WidgetRepositoryProvider.Oci, ownerIndexId: index.Id);
        dbContext.WidgetRepositories.Add(widgetRepo);
        await dbContext.SaveChangesAsync();

        await initializer.InitializeAsync();

        (await dbContext.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == blueprintRepo.Id))
            .Enabled.Should().BeFalse("a disabled index must disable the blueprint repositories it owns");
        (await dbContext.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == pluginRepo.Id))
            .IsEnabled.Should().BeFalse("a disabled index must disable the plugin repositories it owns");
        (await dbContext.WidgetRepositories.AsNoTracking().SingleAsync(r => r.Id == widgetRepo.Id))
            .Enabled.Should().BeFalse("a disabled index must disable the widget repositories it owns");
    }

    private static Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig> Declared(params Reeve.Application.Configuration.IndexConfig[] indexes)
    {
        var config = NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>();
        config.IsManaged.Returns(true);
        config.TryGet().Returns(new Reeve.Application.Configuration.IndexesConfig(indexes));
        return config;
    }

    [Fact]
    public async Task InitializeAsync_does_not_seed_the_official_index_while_the_indexes_are_managed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_does_not_seed_the_official_index_while_the_indexes_are_managed), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow), Declared());

        await initializer.InitializeAsync();

        (await dbContext.ResourceIndexes.AsNoTracking().AnyAsync()).Should().BeFalse("the deployment declares the indexes");
        (await dbContext.BlueprintRepositories.AsNoTracking().AnyAsync(r => r.Url.Contains("reeve-blueprints"))).Should().BeTrue("only the index seed stands down");
    }

    [Fact]
    public async Task InitializeAsync_after_the_section_is_removed_recognises_the_official_rows_by_url_and_seeds_no_duplicate()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_after_the_section_is_removed_recognises_the_official_rows_by_url_and_seeds_no_duplicate), ensureCreated: false);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        await CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), clock, Declared()).InitializeAsync();
        var adminId = (await dbContext.Users.AsNoTracking().SingleAsync(u => u.NormalizedUserName == User.NormalizeUserName("admin"))).Id;
        var declaredId = Reeve.Application.Configuration.ManagedIndexIdentity.RowId("official");
        var credentialId = Reeve.Application.Configuration.ManagedIndexIdentity.CredentialId("official");
        var declaredRow = new ResourceIndex(declaredId, "Official", SeedIds.OfficialIndexUrl, "main", 0, credentialId, adminId, clock.UtcNow);
        var emptiedSeedRow = new ResourceIndex(Guid.NewGuid(), "Reeve Official Index", SeedIds.OfficialIndexUrl, "main", 100, null, adminId, clock.UtcNow);
        dbContext.ResourceIndexes.AddRange(declaredRow, emptiedSeedRow);
        await dbContext.SaveChangesAsync();

        await CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), clock).InitializeAsync();

        var rows = await dbContext.ResourceIndexes.AsNoTracking().Where(i => i.Url.Contains("reeve-index")).ToListAsync();
        rows.Select(r => r.Id).Should().BeEquivalentTo([declaredId, emptiedSeedRow.Id], "the boot seed adds no third row once an official row exists");
    }

    [Fact]
    public async Task InitializeAsync_keeps_the_repositories_of_a_declared_index_and_disables_those_of_an_undeclared_one()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_keeps_the_repositories_of_a_declared_index_and_disables_those_of_an_undeclared_one), ensureCreated: false);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        await CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), clock).InitializeAsync();
        var adminId = (await dbContext.Users.AsNoTracking().SingleAsync(u => u.NormalizedUserName == User.NormalizeUserName("admin"))).Id;
        var declaredId = Reeve.Application.Configuration.ManagedIndexIdentity.RowId("acme");
        var stored = new ResourceIndex(Guid.NewGuid(), "Stored", "https://example.com/stored/index.json", "main", 0, null, adminId, clock.UtcNow);
        var declaredRow = new ResourceIndex(declaredId, "Acme", "https://example.com/acme/index.json", "main", 0, null, adminId, clock.UtcNow);
        dbContext.ResourceIndexes.AddRange(stored, declaredRow);
        var undeclaredRepo = new PluginRepository(Guid.NewGuid(), "example.com/stored-plugin", "Stored plugin", null, isEnabled: true,
            PluginRepositoryProvider.GitHub, adminId, clock.UtcNow, credentialId: null, ownerIndexId: stored.Id);
        var declaredRepo = new PluginRepository(Guid.NewGuid(), "example.com/acme-plugin", "Acme plugin", null, isEnabled: true,
            PluginRepositoryProvider.GitHub, adminId, clock.UtcNow, credentialId: null, ownerIndexId: declaredId);
        dbContext.PluginRepositories.AddRange(undeclaredRepo, declaredRepo);
        await dbContext.SaveChangesAsync();
        var declared = new Reeve.Application.Configuration.IndexConfig(declaredId, "Acme", declaredRow.Url, "main", 0, true, null, "acme");

        await CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), clock, Declared(declared)).InitializeAsync();

        (await dbContext.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == undeclaredRepo.Id)).IsEnabled.Should().BeFalse();
        (await dbContext.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == declaredRepo.Id)).IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task InitializeAsync_reconcile_is_idempotent_when_owned_repos_already_match_their_index()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(InitializeAsync_reconcile_is_idempotent_when_owned_repos_already_match_their_index), ensureCreated: false);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), clock);

        await initializer.InitializeAsync();
        var adminId = (await dbContext.Users.AsNoTracking()
            .SingleAsync(u => u.NormalizedUserName == User.NormalizeUserName("admin"))).Id;

        var index = new ResourceIndex(Guid.NewGuid(), "Consistent Index",
            "https://example.com/consistent/index.json", "main", priority: 50, credentialId: null, adminId, clock.UtcNow);
        dbContext.ResourceIndexes.Add(index);
        var blueprintRepo = new BlueprintRepository(Guid.NewGuid(), "Owned Blueprints",
            "https://example.com/owned-blueprints-c", "main", "/", null, enabled: true,
            BlueprintTrustLevel.Community, adminId, clock.UtcNow, credentialId: null, ownerIndexId: index.Id);
        dbContext.BlueprintRepositories.Add(blueprintRepo);
        await dbContext.SaveChangesAsync();

        await initializer.InitializeAsync();
        await initializer.InitializeAsync();

        (await dbContext.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == blueprintRepo.Id))
            .Enabled.Should().BeTrue("a consistent owned repo stays enabled and untouched across reconciles");
    }

    [Fact]
    public async Task InitializeAsync_seeds_the_household_member_role_without_any_authoring_permission()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(InitializeAsync_seeds_the_household_member_role_without_any_authoring_permission), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();

        var householdMemberCodes = await dbContext.RolePermissions
            .AsNoTracking()
            .Where(entity => entity.RoleId == SeedIds.HouseholdMemberRoleId)
            .Select(entity => entity.Permission.Code)
            .ToListAsync();

        householdMemberCodes.Should().BeEquivalentTo([
            PermissionCodes.RoomsView,
            PermissionCodes.DevicesView,
            PermissionCodes.DevicesControl,
            PermissionCodes.ScenesControl,
            PermissionCodes.UtilityView,
            PermissionCodes.LocationsView,
            PermissionCodes.GeofencesView,
            PermissionCodes.DashboardsView,
        ]);
        householdMemberCodes.Should().NotContain(PermissionCodes.ScenesManage,
            "a resident runs scenes; editing them is authoring authority");
        householdMemberCodes.Should().NotContain(PermissionCodes.GeofencesManage,
            "a resident may see where the household's places are, not move them");
        householdMemberCodes.Should().NotContain(PermissionCodes.BlueprintsInstall,
            "installing a blueprint imports a workflow, which the resident tier has no `automations.manage` to do");

        (await dbContext.RolePermissions.AsNoTracking()
                .AnyAsync(entity => entity.RoleId == SeedIds.PowerUserRoleId
                    && entity.Permission.Code == PermissionCodes.BlueprintsInstall))
            .Should().BeTrue("Power User holds `automations.manage` too, so the install tier grants it nothing new");
    }

    [Fact]
    public async Task InitializeAsync_never_seeds_geofence_management_without_the_read_code()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(InitializeAsync_never_seeds_geofence_management_without_the_read_code), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();

        var grants = await dbContext.RolePermissions
            .AsNoTracking()
            .Where(entity => entity.Permission.Code == PermissionCodes.GeofencesView
                || entity.Permission.Code == PermissionCodes.GeofencesManage)
            .Select(entity => new { entity.RoleId, entity.Permission.Code })
            .ToListAsync();

        var viewers = grants.Where(g => g.Code == PermissionCodes.GeofencesView).Select(g => g.RoleId).ToHashSet();
        var managers = grants.Where(g => g.Code == PermissionCodes.GeofencesManage).Select(g => g.RoleId).ToHashSet();

        managers.Should().BeSubsetOf(viewers,
            "the controller requires view on every route, so manage without view reaches nothing");
        managers.Should().BeEquivalentTo([SeedIds.AdministratorRoleId, SeedIds.PowerUserRoleId]);
        viewers.Should().BeEquivalentTo([
            SeedIds.AdministratorRoleId,
            SeedIds.PowerUserRoleId,
            SeedIds.HouseholdMemberRoleId,
            SeedIds.FamilyMemberRoleId,
            SeedIds.ReadOnlyViewerRoleId,
        ]);
        viewers.Should().NotContain(SeedIds.GuestRoleId,
            "a geofence names where the household lives; Guest is time-boxed device access");
    }

    [Fact]
    public async Task InitializeAsync_never_seeds_camera_media_management_without_the_view_code()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(InitializeAsync_never_seeds_camera_media_management_without_the_view_code), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();

        var grants = await dbContext.RolePermissions
            .AsNoTracking()
            .Where(entity => entity.Permission.Code == PermissionCodes.CamerasMediaView
                || entity.Permission.Code == PermissionCodes.CamerasMediaManage)
            .Select(entity => new { entity.RoleId, entity.Permission.Code })
            .ToListAsync();

        var viewers = grants.Where(g => g.Code == PermissionCodes.CamerasMediaView).Select(g => g.RoleId).ToHashSet();
        var managers = grants.Where(g => g.Code == PermissionCodes.CamerasMediaManage).Select(g => g.RoleId).ToHashSet();

        managers.Should().BeSubsetOf(viewers,
            "MediaPlaneController gates at class level on view, so manage without view reaches nothing");
        managers.Should().BeEquivalentTo([SeedIds.AdministratorRoleId]);
        viewers.Should().BeEquivalentTo([SeedIds.AdministratorRoleId, SeedIds.PowerUserRoleId]);
    }

    [Fact]
    public async Task InitializeAsync_on_a_fresh_database_prunes_the_migration_seeded_scene_editing_from_family_member()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(InitializeAsync_on_a_fresh_database_prunes_the_migration_seeded_scene_editing_from_family_member), ensureCreated: false);

        await CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow)).InitializeAsync();

        var familyMember = await GrantedCodesAsync(dbContext, SeedIds.FamilyMemberRoleId);
        familyMember.Should().Contain(PermissionCodes.ScenesControl).And.NotContain(PermissionCodes.ScenesManage);
        (await GrantedCodesAsync(dbContext, SeedIds.PowerUserRoleId)).Should()
            .Contain([PermissionCodes.ScenesManage, PermissionCodes.ScenesControl]);
    }

    [Fact]
    public async Task InitializeAsync_does_not_re_add_a_default_grant_an_administrator_removed()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(InitializeAsync_does_not_re_add_a_default_grant_an_administrator_removed), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));
        await initializer.InitializeAsync();

        await RemoveGrantAsync(dbContext, SeedIds.FamilyMemberRoleId, PermissionCodes.DevicesControl);
        await RemoveGrantAsync(dbContext, SeedIds.FamilyMemberRoleId, PermissionCodes.DashboardsEdit);
        await RemoveGrantAsync(dbContext, SeedIds.PowerUserRoleId, PermissionCodes.ScenesControl);

        await initializer.InitializeAsync();
        await initializer.InitializeAsync();

        var familyMember = await GrantedCodesAsync(dbContext, SeedIds.FamilyMemberRoleId);
        familyMember.Should().NotContain([PermissionCodes.DevicesControl, PermissionCodes.DashboardsEdit]);
        familyMember.Should().Contain([PermissionCodes.DevicesView, PermissionCodes.ScenesControl]);
        (await GrantedCodesAsync(dbContext, SeedIds.PowerUserRoleId)).Should().NotContain(PermissionCodes.ScenesControl);
    }

    [Fact]
    public async Task A_fresh_boot_gives_family_member_scene_control_without_scene_editing_and_an_operator_regrant_stays()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(A_fresh_boot_gives_family_member_scene_control_without_scene_editing_and_an_operator_regrant_stays), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

        await initializer.InitializeAsync();

        var familyMember = await GrantedCodesAsync(dbContext, SeedIds.FamilyMemberRoleId);
        familyMember.Should().Contain(PermissionCodes.ScenesControl, "Family Member runs scenes");
        familyMember.Should().NotContain(PermissionCodes.ScenesManage, "the seed gives Family Member no scene editing");
        (await GrantedCodesAsync(dbContext, SeedIds.PowerUserRoleId)).Should().Contain([PermissionCodes.ScenesControl, PermissionCodes.ScenesManage]);

        var scenesManage = await dbContext.Permissions.Where(entity => entity.Code == PermissionCodes.ScenesManage)
            .Select(entity => entity.Id).SingleAsync();
        dbContext.RolePermissions.Add(new RolePermission(SeedIds.FamilyMemberRoleId, scenesManage));
        await dbContext.SaveChangesAsync();
        await initializer.InitializeAsync();
        (await GrantedCodesAsync(dbContext, SeedIds.FamilyMemberRoleId)).Should().Contain(PermissionCodes.ScenesManage);

        await RemoveGrantAsync(dbContext, SeedIds.FamilyMemberRoleId, PermissionCodes.ScenesControl);
        await initializer.InitializeAsync();

        (await GrantedCodesAsync(dbContext, SeedIds.FamilyMemberRoleId)).Should().NotContain(PermissionCodes.ScenesControl);
    }

    [Fact]
    public async Task A_family_member_may_run_scenes_but_not_edit_them()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_family_member_may_run_scenes_but_not_edit_them), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));
        await initializer.InitializeAsync();
        var taylor = new User(Guid.NewGuid(), "taylor", "Taylor", "taylor@example.com", UserStatus.Active, false);
        dbContext.Users.Add(taylor);
        dbContext.UserRoles.Add(new UserRole(taylor.Id, SeedIds.FamilyMemberRoleId, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();
        var authorization = new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), new TestClock(DateTimeOffset.UtcNow));

        var run = () => authorization.EnsurePermissionAsync(taylor.Id, PermissionCodes.ScenesControl);
        var edit = () => authorization.EnsurePermissionAsync(taylor.Id, PermissionCodes.ScenesManage);

        await run.Should().NotThrowAsync();
        await edit.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task InitializeAsync_cut_short_before_the_grants_commit_leaves_the_new_code_uncatalogued_for_the_next_boot()
    {
        var name = nameof(InitializeAsync_cut_short_before_the_grants_commit_leaves_the_new_code_uncatalogued_for_the_next_boot);
        using var dbContext = TestDbContextFactory.Create(name, ensureCreated: false);
        await CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow)).InitializeAsync();
        await dbContext.RolePermissions
            .Where(entity => entity.Permission.Code == PermissionCodes.LocationsView)
            .ExecuteDeleteAsync();
        await dbContext.Permissions.Where(entity => entity.Code == PermissionCodes.LocationsView).ExecuteDeleteAsync();
        dbContext.ChangeTracker.Clear();

        using (var dying = TestDbContextFactory.Create(name, ensureFresh: false, ensureCreated: false, interceptors: [new FailSaveCarryingGrantsInterceptor()]))
        {
            var cutShort = () => CreateInitializer(dying, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow)).InitializeAsync();
            await cutShort.Should().ThrowAsync<InvalidOperationException>();
        }

        (await dbContext.Permissions.AnyAsync(entity => entity.Code == PermissionCodes.LocationsView)).Should().BeFalse();

        await CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow)).InitializeAsync();

        (await GrantedCodesAsync(dbContext, SeedIds.FamilyMemberRoleId)).Should().Contain(PermissionCodes.LocationsView);
    }

    private sealed class FailSaveCarryingGrantsInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<RolePermission>().Any(entry => entry.State == EntityState.Added))
            {
                throw new InvalidOperationException("simulated crash while the grants commit");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task InitializeAsync_grants_locations_view_once_on_upgrade_and_respects_a_later_removal()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(InitializeAsync_grants_locations_view_once_on_upgrade_and_respects_a_later_removal), ensureCreated: false);
        var initializer = CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));
        await initializer.InitializeAsync();

        await dbContext.RolePermissions
            .Where(entity => entity.Permission.Code == PermissionCodes.LocationsView)
            .ExecuteDeleteAsync();
        await dbContext.Permissions.Where(entity => entity.Code == PermissionCodes.LocationsView).ExecuteDeleteAsync();
        dbContext.ChangeTracker.Clear();

        await initializer.InitializeAsync();

        (await GrantedCodesAsync(dbContext, SeedIds.FamilyMemberRoleId)).Should().Contain(PermissionCodes.LocationsView);

        await RemoveGrantAsync(dbContext, SeedIds.FamilyMemberRoleId, PermissionCodes.LocationsView);
        await initializer.InitializeAsync();

        (await GrantedCodesAsync(dbContext, SeedIds.FamilyMemberRoleId)).Should().NotContain(PermissionCodes.LocationsView);
        (await GrantedCodesAsync(dbContext, SeedIds.HouseholdMemberRoleId)).Should().Contain(PermissionCodes.LocationsView);
    }

    private static Task<List<string>> GrantedCodesAsync(ReeveDbContext dbContext, Guid roleId) =>
        dbContext.RolePermissions
            .AsNoTracking()
            .Where(entity => entity.RoleId == roleId)
            .Select(entity => entity.Permission.Code)
            .ToListAsync();

    private static async Task RemoveGrantAsync(ReeveDbContext dbContext, Guid roleId, string code)
    {
        await dbContext.RolePermissions
            .Where(entity => entity.RoleId == roleId && entity.Permission.Code == code)
            .ExecuteDeleteAsync();
        dbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task InitializeAsync_on_an_empty_database_records_both_histories_and_adds_the_keys_and_indexes_on_the_library_tables()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(InitializeAsync_on_an_empty_database_records_both_histories_and_adds_the_keys_and_indexes_on_the_library_tables), ensureCreated: false);

        await CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow)).InitializeAsync();

        (await dbContext.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await ReadHistoryAsync(dbContext, "public", "__EFMigrationsHistory")).Should().BeEquivalentTo(
            dbContext.Database.GetMigrations(), "the host records exactly the chain its assembly defines, nothing of the replaced one");
        (await ReadHistoryAsync(dbContext, "automation", "__WorkflowMigrationsHistory")).Should().NotBeEmpty(
            "the library's chain is applied before the host's, which holds keys into its tables");

        (await dbContext.Database.SqlQueryRaw<string>(
            """
            SELECT c.conname || ' ' || rel.relname || '.' || att.attname || ' delete=' || c.confdeltype::text AS "Value"
            FROM pg_constraint c
            JOIN pg_class rel ON rel.oid = c.conrelid
            JOIN unnest(c.conkey) AS k(attnum) ON TRUE
            JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = k.attnum
            WHERE c.contype = 'f' AND c.confrelid = 'automation.workflows'::regclass
              AND c.conname IN ('FK_automations_workflows_WorkflowId', 'FK_blueprint_installations_workflows_WorkflowId',
                                'FK_workflow_enabled_states_workflows_workflow_id')
            """)
            .ToListAsync()).Should().BeEquivalentTo(
                "FK_automations_workflows_WorkflowId automations.WorkflowId delete=r",
                "FK_blueprint_installations_workflows_WorkflowId blueprint_installations.WorkflowId delete=r",
                "FK_workflow_enabled_states_workflows_workflow_id workflow_enabled_states.workflow_id delete=c");
        (await dbContext.Database.SqlQueryRaw<string>(
            "SELECT indexname AS \"Value\" FROM pg_indexes WHERE indexname IN ('ix_workflow_execution_logs_open', 'ix_workflow_executions_state_journal_entry')")
            .ToListAsync()).Should().BeEquivalentTo(["ix_workflow_execution_logs_open"], "the 1.x state table and its index are gone");
        (await OneXTablesAsync(dbContext)).Should().BeEmpty();
    }

    [Fact]
    public async Task InitializeAsync_over_a_1_x_workflow_schema_cancels_the_unfinished_run_and_drops_the_1_x_tables()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(InitializeAsync_over_a_1_x_workflow_schema_cancels_the_unfinished_run_and_drops_the_1_x_tables), ensureCreated: false);
        var connectionString = dbContext.Database.GetConnectionString()!;
        await using (var workflows = TestDbContextFactory.WorkflowContext(connectionString))
        {
            await workflows.Database.GetService<IMigrator>().MigrateAsync("20261222210048_WorkflowMachineRunHistoryReads");
        }

        await dbContext.Database.MigrateAsync();
        var workflowId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var unfinished = Guid.NewGuid();
        var finished = Guid.NewGuid();
        var stateId = Guid.NewGuid();
        var state = JsonSerializer.Serialize(new
        {
            CheckpointFormat = "reeve-workflow/checkpoint@1",
            ExecutionStateId = stateId,
            JournalExecutionId = unfinished,
        });
        var startedAt = new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero);
        await dbContext.ArrangeByHandAsync(() => dbContext.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO automation.workflows
                (id, name, has_import_warnings, mode, max_concurrent_runs, max_queued_runs, overflow_behavior,
                 created_by_user_id, created_at_utc, updated_at_utc)
            VALUES ({workflowId}, 'from 1.x', FALSE, 0, 1, 10, 0, {Guid.NewGuid()}, {startedAt}, {startedAt});
            INSERT INTO automation.workflow_versions
                (id, workflow_id, version_number, definition_json, created_by_user_id, created_at_utc, is_published, published_at_utc)
            VALUES ({versionId}, {workflowId}, 1, {"{}"}::jsonb, {Guid.NewGuid()}, {startedAt}, TRUE, {startedAt});
            INSERT INTO automation.workflow_execution_logs
                (id, workflow_id, workflow_version_id, status, started_at_utc, completed_at_utc)
            VALUES
                ({unfinished}, {workflowId}, {versionId}, 0, {startedAt}, NULL),
                ({finished}, {workflowId}, {versionId}, 1, {startedAt}, {startedAt.AddMinutes(1)});
            INSERT INTO automation.workflow_executions_state
                (execution_id, workflow_id, workflow_version, status, current_block_path, variables_json,
                 last_transition_utc, started_at_utc, version)
            VALUES ({stateId}, {workflowId}, 1, 'Suspended', 'wait-for-door', {state}::jsonb, {startedAt}, {startedAt}, 1);
            INSERT INTO automation.workflow_suspensions
                (id, execution_log_id, workflow_id, block_id, kind, status, config_json, state_payload_json,
                 suspended_at_utc, timeout_at_utc)
            VALUES ({Guid.NewGuid()}, {unfinished}, {workflowId}, 'wait-for-door', 0, 'Suspended', {"{}"}::jsonb,
                    {state}::jsonb, {startedAt}, {startedAt.AddYears(1)});
            """));
        (await OneXTablesAsync(dbContext)).Should().NotBeEmpty();

        await CreateInitializer(dbContext, new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow)).InitializeAsync();

        dbContext.ChangeTracker.Clear();
        var logs = await dbContext.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().ToListAsync();
        var cancelled = logs.Single(log => log.Id == unfinished);
        (cancelled.Status, cancelled.FailureReason).Should().Be((WorkflowExecutionStatus.Cancelled, "cancelled-by-upgrade"));
        cancelled.CompletedAtUtc.Should().NotBeNull();
        (await dbContext.Database.SqlQuery<string>(
            $"""SELECT "Message" AS "Value" FROM automation.workflow_execution_log_entries WHERE "ExecutionLogId" = {unfinished}""")
            .ToListAsync()).Should().ContainSingle().Which.Should().Contain("wait-for-door");
        var untouched = logs.Single(log => log.Id == finished);
        (untouched.Status, untouched.FailureReason, untouched.CompletedAtUtc)
            .Should().Be((WorkflowExecutionStatus.Succeeded, null, startedAt.AddMinutes(1)));
        (await OneXTablesAsync(dbContext)).Should().BeEmpty();
    }

    private static async Task<IReadOnlyList<string>> OneXTablesAsync(ReeveDbContext dbContext) =>
        await dbContext.Database.SqlQueryRaw<string>(
            """
            SELECT table_name AS "Value" FROM information_schema.tables
            WHERE table_schema = 'automation' AND table_name IN (
                'workflow_executions_state', 'workflow_suspensions', 'workflow_suspension_dependency_keys',
                'workflow_debug_sessions', 'workflow_debug_snapshots', 'workflow_debug_blobs',
                'workflow_restart_generations', 'workflow_restart_waiters')
            """).ToListAsync();

    private sealed class CommandErrorProbe : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string database;
        private readonly ConcurrentQueue<string> commandTexts = new();
        private readonly List<IDisposable> subscriptions = [];
        private readonly IDisposable allListeners;
        private bool disposed;

        public CommandErrorProbe(string database)
        {
            this.database = database;
            allListeners = DiagnosticListener.AllListeners.Subscribe(this);
        }

        public IReadOnlyCollection<string> CommandTexts => commandTexts.ToArray();

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name != DbLoggerCategory.Name) return;
            lock (subscriptions)
            {
                if (!disposed)
                    subscriptions.Add(listener.Subscribe(this, name => name == RelationalEventId.CommandError.Name));
            }
        }

        public void OnNext(KeyValuePair<string, object?> diagnostic)
        {
            if (diagnostic.Key == RelationalEventId.CommandError.Name
                && diagnostic.Value is CommandErrorEventData error
                && error.Command.Connection?.Database == database)
                commandTexts.Enqueue(error.Command.CommandText);
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void Dispose()
        {
            allListeners.Dispose();
            lock (subscriptions)
            {
                disposed = true;
                foreach (var subscription in subscriptions) subscription.Dispose();
                subscriptions.Clear();
            }
        }
    }

    private static async Task<IReadOnlyList<string>> ReadHistoryAsync(ReeveDbContext dbContext, string schema, string table)
    {
        var sql = $"SELECT \"MigrationId\" AS \"Value\" FROM {schema}.\"{table}\"";
        return await dbContext.Database.SqlQueryRaw<string>(sql).ToListAsync();
    }

    private static ReeveDatabaseInitializer CreateInitializer(
        ReeveDbContext dbContext,
        Pbkdf2PasswordHasher passwordHasher,
        TestClock clock,
        Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>? indexes = null,
        Reeve.Workloads.EntityFrameworkCore.Persistence.WorkloadsDbContext? workloads = null)
    {
        var logger = Substitute.For<ILogger<DemoSeed>>();
        var demoSeed = new DemoSeed(dbContext, logger, passwordHasher, clock);

        var keyManager = Substitute.For<IKeyManager>();
        keyManager.GetAllKeys().Returns([]);
        var key = Substitute.For<IKey>();
        key.KeyId.Returns(Guid.NewGuid());
        key.ExpirationDate.Returns(DateTimeOffset.UtcNow.AddDays(30));
        keyManager.CreateNewKey(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns(key);
        var keyBootstrapper = new DataProtectionKeyBootstrapper(
            dbContext,
            keyManager,
            Options.Create(new KeyManagementOptions()),
            Substitute.For<ILogger<DataProtectionKeyBootstrapper>>(),
            new DataProtectionKekContext(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataProtection:SecretSettingsResolved"] = "true"
            }).Build(), Substitute.For<ISecretResolver>(), new Reeve.Infrastructure.Observability.KnownSecretRegistry()));

        return new ReeveDatabaseInitializer(
            dbContext,
            passwordHasher,
            clock,
            Options.Create(new BootstrapAdminOptions
            {
                UserName = "admin",
                InitialPassword = "ChangeMeNow!123",
                DisplayName = "Bootstrap Administrator",
                Email = "admin@localhost"
            }),
            Options.Create(new DemoModeOptions { Enabled = false }),
            demoSeed,
            Substitute.For<ILogger<ReeveDatabaseInitializer>>(),
            workloads ?? Reeve.Workloads.Testing.WorkloadsTestContext.For(dbContext),
            new WorkflowSchemaMigratorOver(dbContext.Database.GetConnectionString()!),
            TestDbContextFactory.WorkflowContext(dbContext.Database.GetConnectionString()!),
            keyBootstrapper,
            indexes ?? NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>());
    }

    private sealed class WorkflowSchemaMigratorOver(string connectionString) : ReeveWorkflow.EntityFrameworkCore.IWorkflowSchemaMigrator
    {
        public Task MigrateAsync(CancellationToken cancellationToken = default) =>
            TestDbContextFactory.MigrateWorkflowSchemaAsync(connectionString);
    }
}
