using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("InfrastructureIntegration")]
public sealed class OidcRoleSyncTests
{
    private const string AdministratorRole = "Administrator";
    private const string HouseholdMemberRole = "Household Member";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_sync_applies_the_asserted_roles_and_answers_with_their_permissions()
    {
        await using var account = await SyncedAccount.CreateAsync(SeedIds.HouseholdMemberRoleId);

        var roles = await account.SyncAsync([AdministratorRole]);

        account.CurrentRoleIds().Should().Equal(SeedIds.AdministratorRoleId);
        var granted = account.PermissionCodesOf(SeedIds.AdministratorRoleId);
        granted.Should().NotBeEmpty("the assertion below is vacuous if the seeded role grants nothing");
        AuthorizationPolicyEvaluator.ResolvePermissions(roles).Should().BeEquivalentTo(granted);
        var metadata = account.AuditMetadata();
        metadata.GetProperty("outcome").GetString().Should().Be("applied");
        StringsOf(metadata, "rolesBefore").Should().Equal(HouseholdMemberRole);
        StringsOf(metadata, "rolesAfter").Should().Equal(AdministratorRole);
    }

    [Fact]
    public async Task An_empty_claim_falls_back_to_household_member_and_says_so()
    {
        await using var account = await SyncedAccount.CreateAsync(SeedIds.AdministratorRoleId);

        await account.SyncAsync([], "reeve_roles");

        account.CurrentRoleIds().Should().Equal(SeedIds.HouseholdMemberRoleId);
        var metadata = account.AuditMetadata();
        metadata.GetProperty("outcome").GetString().Should().Be("claim_empty");
        metadata.GetProperty("claimValueCount").GetInt32().Should().Be(0);
        metadata.GetProperty("rolesClaimName").GetString().Should().Be("reeve_roles");
        StringsOf(metadata, "rolesBefore").Should().Equal(AdministratorRole);
        StringsOf(metadata, "rolesAfter").Should().Equal(HouseholdMemberRole);
    }

    [Fact]
    public async Task An_unmatched_claim_is_told_apart_from_an_empty_one()
    {
        await using var account = await SyncedAccount.CreateAsync(SeedIds.AdministratorRoleId);

        await account.SyncAsync(["warehouse-staff", "offline_access"]);

        account.CurrentRoleIds().Should().Equal(SeedIds.HouseholdMemberRoleId);
        var metadata = account.AuditMetadata();
        metadata.GetProperty("outcome").GetString().Should().Be("no_match");
        metadata.GetProperty("claimValueCount").GetInt32().Should().Be(2);
        StringsOf(metadata, "claimValues").Should().Equal("warehouse-staff", "offline_access");
    }

    [Fact]
    public async Task The_built_in_administrator_keeps_Administrator_and_its_permissions()
    {
        await using var account = await SyncedAccount.CreateAsync(SeedIds.AdministratorRoleId, builtInAdministrator: true);

        var roles = await account.SyncAsync([]);

        account.CurrentRoleIds().Should().Contain(SeedIds.AdministratorRoleId);
        AuthorizationPolicyEvaluator.ResolvePermissions(roles).Should().Contain(account.PermissionCodesOf(SeedIds.AdministratorRoleId));
        account.AuditMetadata().GetProperty("builtInAdministratorKept").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_sync_that_changes_nothing_writes_no_audit_entry()
    {
        await using var account = await SyncedAccount.CreateAsync(SeedIds.HouseholdMemberRoleId);

        await account.SyncAsync(["UnknownRole"]);

        account.CurrentRoleIds().Should().Equal(SeedIds.HouseholdMemberRoleId);
        account.AuditEntries().Should().BeEmpty();
    }

    [Fact]
    public async Task The_audit_entry_lands_in_the_same_save_as_the_role_change()
    {
        var saves = new SaveChangesRecorder();
        await using var account = await SyncedAccount.CreateAsync(SeedIds.AdministratorRoleId, interceptors: [saves]);

        await account.SyncAsync([]);

        saves.Batches.Should().ContainSingle(batch =>
            batch.Contains(nameof(UserRole)) && batch.Contains(nameof(AuditEntry)),
            "the role change and the entry explaining it must commit or roll back together");
    }

    private static string[] StringsOf(JsonElement metadata, string propertyName) =>
        metadata.GetProperty(propertyName).EnumerateArray().Select(value => value.GetString()!).ToArray();

    private sealed class SyncedAccount : IAsyncDisposable
    {
        private readonly ReeveDbContext db;
        private readonly Guid userId;

        private SyncedAccount(ReeveDbContext db, Guid userId)
        {
            this.db = db;
            this.userId = userId;
        }

        public static async Task<SyncedAccount> CreateAsync(
            Guid seededRoleId, bool builtInAdministrator = false, IEnumerable<IInterceptor>? interceptors = null)
        {
            var db = TestDbContextFactory.Create($"role-sync-{Guid.NewGuid():N}", interceptors: [.. interceptors ?? []]);
            var user = new User(Guid.NewGuid(), "oidc-user", "OIDC User", "oidc-user@example.com", UserStatus.Active, builtInAdministrator);
            db.Users.Add(user);
            db.UserRoles.Add(new UserRole(user.Id, seededRoleId, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(Token);
            db.ChangeTracker.Clear();
            return new SyncedAccount(db, user.Id);
        }

        public Task<IReadOnlyList<Role>> SyncAsync(IReadOnlyCollection<string> claimValues, string rolesClaimName = "roles") =>
            OidcRoleSync.ApplyAsync(
                db, userId, "Authentik", rolesClaimName, claimValues, DateTimeOffset.UtcNow, NullLogger.Instance, Token);

        public Guid[] CurrentRoleIds() =>
            db.UserRoles.AsNoTracking().Where(role => role.UserId == userId).Select(role => role.RoleId).ToArray();

        public string[] PermissionCodesOf(Guid roleId) =>
            db.RolePermissions.AsNoTracking().Where(mapping => mapping.RoleId == roleId).Select(mapping => mapping.Permission.Code).ToArray();

        public List<AuditEntry> AuditEntries() =>
            db.AuditEntries.AsNoTracking()
                .Where(entry => entry.EventType == OidcRoleSyncAudit.EventType && entry.UserId == userId)
                .ToList();

        public JsonElement AuditMetadata() =>
            JsonElement.Parse(AuditEntries().Should().ContainSingle().Subject.MetadataJson!);

        public ValueTask DisposeAsync() => db.DisposeAsync();
    }

    private sealed class SaveChangesRecorder : ISaveChangesInterceptor
    {
        public List<HashSet<string>> Batches { get; } = [];

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var entries = eventData.Context!.ChangeTracker.Entries()
                .Where(entry => entry.State is EntityState.Added
                    or EntityState.Modified
                    or EntityState.Deleted)
                .Select(entry => entry.Entity.GetType().Name)
                .ToHashSet();

            Batches.Add(entries);
            return ValueTask.FromResult(result);
        }
    }
}
