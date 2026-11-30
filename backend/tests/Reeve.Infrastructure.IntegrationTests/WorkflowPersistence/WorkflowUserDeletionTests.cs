using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Reeve.Application.Administration;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using NSubstitute;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.WorkflowPersistence;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowUserDeletionTests
{
    private static AdministrationService CreateService(ReeveDbContext dbContext)
    {
        var authService = Substitute.For<IAuthorizationService>();
        authService.GetGrantablePermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlySet<string>?)null);

        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            dbContext,
            TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>.Instance);

        return new AdministrationService(dbContext, dbContext.WorkflowStore(), WorkflowContextForTests.TransactionFor(dbContext), new Pbkdf2PasswordHasher(), new PasswordPolicyValidator(), authService,
            Substitute.For<ISessionStore>(), Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>(), new TestClock(DateTimeOffset.UtcNow),
            new Reeve.Tests.Shared.OidcConfigFromStore(settingsStore),
            new SignInMethodReader(dbContext, new Reeve.Tests.Shared.OidcConfigFromStore(settingsStore)), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), HomeConfigs.Over(dbContext), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, NSubstitute.Substitute.For<Reeve.Application.Abstractions.IAcknowledgedWriteFollowUp>(), NSubstitute.Substitute.For<Reeve.Application.Locations.IUserPresenceDeviceRemoval>());
    }

    private static async Task<User> AddUserAsync(ReeveDbContext dbContext, string userName, Guid roleId)
    {
        var user = new User(Guid.NewGuid(), userName, userName, $"{userName}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, roleId, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();
        return user;
    }

    private static Workflow NewWorkflow(Guid ownerId, string name) =>
        SeededWorkflow.New(Guid.NewGuid(), name, null, "{}", null, null, true, ownerId, DateTimeOffset.UtcNow);

    [Fact]
    public async Task The_database_no_longer_refuses_to_delete_a_user_who_owns_a_workflow()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(The_database_no_longer_refuses_to_delete_a_user_who_owns_a_workflow));
        var owner = await AddUserAsync(dbContext, "owner", SeedIds.HouseholdMemberRoleId);
        await dbContext.SeedWorkflowAsync(NewWorkflow(owner.Id, "orphan-me"));
        await dbContext.Database.ExecuteSqlRawAsync(
            "DELETE FROM auth.user_roles WHERE \"UserId\" = {0};", owner.Id);

        var deleteTheUser = async () => await dbContext.Database.ExecuteSqlRawAsync(
            "DELETE FROM auth.users WHERE \"Id\" = {0};", owner.Id);

        await dbContext.Database.ExecuteSqlRawAsync(
            """
            ALTER TABLE automation.workflows ADD CONSTRAINT probe_owner_fk
            FOREIGN KEY (created_by_user_id) REFERENCES auth.users("Id") ON DELETE RESTRICT;
            """);
        (await deleteTheUser.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.RestrictViolation);

        await dbContext.Database.ExecuteSqlRawAsync(
            "ALTER TABLE automation.workflows DROP CONSTRAINT probe_owner_fk;");

        await deleteTheUser.Should().NotThrowAsync(
            "the shipped schema has no such key any more — the workflow tables left Reeve's identity schema");
    }

    [Fact]
    public async Task Deleting_a_user_who_owns_a_workflow_is_still_refused_by_the_service()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Deleting_a_user_who_owns_a_workflow_is_still_refused_by_the_service));
        var admin = await AddUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId);
        var owner = await AddUserAsync(dbContext, "owner", SeedIds.HouseholdMemberRoleId);
        await dbContext.SeedWorkflowAsync(NewWorkflow(owner.Id, "kept"));
        var service = CreateService(dbContext);

        var action = () => service.DeleteUserAsync(admin.Id, owner.Id);

        (await action.Should().ThrowAsync<UserOwnsResourcesException>())
            .Which.Message.Should().Contain("workflow");
        dbContext.Users.Should().Contain(user => user.Id == owner.Id);
    }

    [Fact]
    public async Task Deleting_a_user_who_only_authored_a_version_is_refused_too()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Deleting_a_user_who_only_authored_a_version_is_refused_too));
        var admin = await AddUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId);
        var owner = await AddUserAsync(dbContext, "owner", SeedIds.HouseholdMemberRoleId);
        var author = await AddUserAsync(dbContext, "author", SeedIds.HouseholdMemberRoleId);

        var workflow = NewWorkflow(owner.Id, "authored-by-someone-else");
        await dbContext.SeedWorkflowAsync(workflow);
        dbContext.WorkflowStore().WorkflowVersions.Add(new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 2, "{}", null, null, author.Id, DateTimeOffset.UtcNow));
        await dbContext.SaveBothAsync();
        var service = CreateService(dbContext);

        var action = () => service.DeleteUserAsync(admin.Id, author.Id);

        (await action.Should().ThrowAsync<UserOwnsResourcesException>())
            .Which.Message.Should().Contain("workflow version");
    }

    [Fact]
    public async Task Deleting_a_user_takes_only_their_own_debug_sessions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Deleting_a_user_takes_only_their_own_debug_sessions));
        var admin = await AddUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId);
        var doomed = await AddUserAsync(dbContext, "doomed", SeedIds.HouseholdMemberRoleId);
        var bystander = await AddUserAsync(dbContext, "bystander", SeedIds.HouseholdMemberRoleId);

        var workflow = NewWorkflow(admin.Id, "debugged");
        await dbContext.SeedWorkflowAsync(workflow);
        var doomedSession = new WorkflowDebugSession(Guid.NewGuid(), workflow.Id, doomed.Id, DateTimeOffset.UtcNow);
        var keptSession = new WorkflowDebugSession(Guid.NewGuid(), workflow.Id, bystander.Id, DateTimeOffset.UtcNow);
        dbContext.WorkflowStore().WorkflowDebugSessions.AddRange(doomedSession, keptSession);
        await dbContext.SaveBothAsync();
        var service = CreateService(dbContext);

        await service.DeleteUserAsync(admin.Id, doomed.Id);

        var remaining = await dbContext.WorkflowStore().WorkflowDebugSessions.AsNoTracking()
            .Select(session => session.Id).ToListAsync();
        remaining.Should().Equal(keptSession.Id);
    }

    [Fact]
    public async Task Deleting_a_user_deletes_their_automation_folders_and_moves_what_was_filed_in_them_to_the_root()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Deleting_a_user_deletes_their_automation_folders_and_moves_what_was_filed_in_them_to_the_root));
        var admin = await AddUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId);
        var doomed = await AddUserAsync(dbContext, "doomed", SeedIds.HouseholdMemberRoleId);
        var now = DateTimeOffset.UtcNow;
        var doomedFolder = new AutomationFolder(Guid.NewGuid(), "Mine", null, null, doomed.Id, now);
        var keptFolder = new AutomationFolder(Guid.NewGuid(), "Admin's", null, null, admin.Id, now);
        dbContext.AutomationFolders.AddRange(doomedFolder, keptFolder);
        var filed = SeededWorkflow.New(Guid.NewGuid(), "filed", null, "{}", null, null, true, admin.Id, now, doomedFolder.Id);
        await dbContext.SeedWorkflowAsync(filed);
        var automation = new Automation(Guid.NewGuid(), "Filed", null, filed.Id, null, true, false, admin.Id, now, doomedFolder.Id);
        dbContext.Automations.Add(automation);
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext);

        await service.DeleteUserAsync(admin.Id, doomed.Id);

        (await dbContext.Users.AsNoTracking().AnyAsync(user => user.Id == doomed.Id)).Should().BeFalse();
        (await dbContext.AutomationFolders.AsNoTracking().Select(folder => folder.Id).ToListAsync()).Should().Equal(keptFolder.Id);
        (await dbContext.Automations.AsNoTracking().SingleAsync(row => row.Id == automation.Id)).FolderId.Should().BeNull();
        (await dbContext.WorkflowStore().Workflows.AsNoTracking().SingleAsync(row => row.Id == filed.Id)).HostMetadata.Should().BeNull();
    }

    [Fact]
    public async Task A_user_delete_that_fails_on_the_host_leaves_their_debug_sessions_alone()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(A_user_delete_that_fails_on_the_host_leaves_their_debug_sessions_alone));
        var connectionString = dbContext.Database.GetConnectionString()!;
        var admin = await AddUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId);
        var doomed = await AddUserAsync(dbContext, "doomed", SeedIds.HouseholdMemberRoleId);

        var workflow = NewWorkflow(admin.Id, "debugged");
        await dbContext.SeedWorkflowAsync(workflow);
        var session = new WorkflowDebugSession(Guid.NewGuid(), workflow.Id, doomed.Id, DateTimeOffset.UtcNow);
        dbContext.WorkflowStore().WorkflowDebugSessions.Add(session);
        await dbContext.SaveBothAsync();

        using var faulting = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString)
            .UseTimescaleDb()
            .AddInterceptors(new ThrowOnSave())
            .Options);

        var delete = async () => await CreateService(faulting).DeleteUserAsync(admin.Id, doomed.Id);
        await delete.Should().ThrowAsync<InvalidOperationException>();

        await using var verifyWorkflow = WorkflowContextForTests.Over(connectionString);
        (await verifyWorkflow.WorkflowDebugSessions.AsNoTracking().AnyAsync(s => s.Id == session.Id))
            .Should().BeTrue("the session half must roll back with the host half");

        using var verifyHost = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString).UseTimescaleDb().Options);
        (await verifyHost.Users.AsNoTracking().AnyAsync(u => u.Id == doomed.Id)).Should().BeTrue();
    }

    private sealed class ThrowOnSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("injected: the host save fails");
    }
}
