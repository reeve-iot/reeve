using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Authorization.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class AccessStateLoaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Loads_every_user_with_status_codes_overrides_windows_and_the_time_zone()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_every_user_with_status_codes_overrides_windows_and_the_time_zone)}-{Guid.NewGuid():N}");
        var device = AddDevice(db);
        var viewerRole = AddRole(db, "viewer", "devices.view", "devices.control");
        var active = AddUser(db, UserStatus.Active, viewerRole);
        var disabled = AddUser(db, UserStatus.Disabled, viewerRole);
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(active.Id, device.Id, DeviceAccessOverrideMode.Hidden, Now));
        db.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(
            Guid.NewGuid(), active.Id, device.Id, DayOfWeek.Tuesday, new TimeOnly(8, 0), new TimeOnly(17, 30)));
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        var rows = await AccessStateLoader.LoadAsync(read, CancellationToken.None);

        rows.Users.Should().Contain([(active.Id, UserStatus.Active), (disabled.Id, UserStatus.Disabled)]);
        rows.RoleCodes.Where(row => row.UserId == active.Id).Select(row => row.Code)
            .Should().BeEquivalentTo(["devices.view", "devices.control"]);
        rows.RoleCodes.Where(row => row.UserId == disabled.Id).Should().HaveCount(2, "codes are loaded for a disabled user too");
        rows.Overrides.Should().Contain((active.Id, device.Id, DeviceAccessOverrideMode.Hidden));
        rows.Windows.Should().Contain((active.Id, device.Id, DayOfWeek.Tuesday, new TimeOnly(8, 0), new TimeOnly(17, 30)));
    }

    [Fact]
    public async Task Loads_role_names_scene_rules_and_tokens_that_are_not_revoked()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_role_names_scene_rules_and_tokens_that_are_not_revoked)}-{Guid.NewGuid():N}");
        var roleId = AddRole(db, "viewer", "scenes.control");
        var user = AddUser(db, UserStatus.Active, roleId);
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, user.Id, Now);
        db.Scenes.Add(scene);
        db.SceneAccessOverrides.Add(new SceneAccessOverride(user.Id, scene.Id, SceneAccessOverrideMode.Hidden, Now));
        db.SceneAccessTimeWindows.Add(new SceneAccessTimeWindow(
            Guid.NewGuid(), user.Id, scene.Id, DayOfWeek.Friday, new TimeOnly(18, 0), new TimeOnly(22, 0)));
        var live = AddToken(db, user.Id, Now.AddDays(1));
        var revoked = AddToken(db, user.Id, Now.AddDays(1));
        revoked.Revoke(Now);
        await db.SaveChangesAsync();

        var rows = await AccessStateLoader.LoadAsync(db, CancellationToken.None);

        rows.RoleNames.Should().Contain((user.Id, db.Roles.Local.Single(role => role.Id == roleId).Name));
        rows.SceneOverrides.Should().Contain((user.Id, scene.Id, SceneAccessOverrideMode.Hidden));
        rows.SceneWindows.Should().Contain((user.Id, scene.Id, DayOfWeek.Friday, new TimeOnly(18, 0), new TimeOnly(22, 0)));
        var state = AccessState.Build(rows);
        state.IsTokenLive(live.Id, Now).Should().BeTrue();
        state.IsTokenLive(revoked.Id, Now).Should().BeFalse();
    }

    [Fact]
    public async Task Does_not_see_an_access_change_committed_after_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Does_not_see_an_access_change_committed_after_the_snapshot)}-{Guid.NewGuid():N}");
        var role = AddRole(db, "viewer", "devices.view");
        var before = AddUser(db, UserStatus.Active, role);
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        (await AccessStateLoader.LoadAsync(read, CancellationToken.None)).Users.Select(user => user.Id).Should().Contain(before.Id);

        var after = AddUser(db, UserStatus.Active, role);
        db.RolePermissions.Add(new RolePermission(role, await PermissionIdAsync(db, "devices.control")));
        await db.SaveChangesAsync();

        var rows = await AccessStateLoader.LoadAsync(read, CancellationToken.None);
        rows.Users.Select(user => user.Id).Should().Contain(before.Id).And.NotContain(after.Id, "the pass's snapshot predates the second user");
        rows.RoleCodes.Where(row => row.UserId == before.Id).Select(row => row.Code)
            .Should().BeEquivalentTo(["devices.view"], "nor the permission granted to the role after it");
    }

    [Fact]
    public async Task A_user_without_roles_loads_with_no_codes()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_user_without_roles_loads_with_no_codes)}-{Guid.NewGuid():N}");
        var bare = AddUser(db, UserStatus.Active, roleId: null);
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        await using var read = pass.CreateReadContext();
        var rows = await AccessStateLoader.LoadAsync(read, CancellationToken.None);

        rows.Users.Should().Contain((bare.Id, UserStatus.Active));
        rows.RoleCodes.Should().NotContain(row => row.UserId == bare.Id);
    }

    private static Guid AddRole(ReeveDbContext db, string name, params string[] codes)
    {
        var role = new Role(Guid.NewGuid(), $"{name}-{Guid.NewGuid():N}", name, false);
        db.Roles.Add(role);
        foreach (var code in codes)
        {
            var permission = db.Permissions.Local.FirstOrDefault(p => p.Code == code) ?? db.Permissions.FirstOrDefault(p => p.Code == code);
            if (permission is null)
            {
                permission = new Permission(Guid.NewGuid(), code, code, code, false);
                db.Permissions.Add(permission);
            }

            db.RolePermissions.Add(new RolePermission(role.Id, permission.Id));
        }

        return role.Id;
    }

    private static async Task<Guid> PermissionIdAsync(ReeveDbContext db, string code)
    {
        var existing = await db.Permissions.FirstOrDefaultAsync(p => p.Code == code);
        if (existing is not null) return existing.Id;
        var permission = new Permission(Guid.NewGuid(), code, code, code, false);
        db.Permissions.Add(permission);
        await db.SaveChangesAsync();
        return permission.Id;
    }

    private static User AddUser(ReeveDbContext db, UserStatus status, Guid? roleId)
    {
        var id = Guid.NewGuid();
        var user = new User(id, $"user-{id:N}", "User", null, UserStatus.Active, false);
        if (status != UserStatus.Active) user.SetStatus(status);
        db.Users.Add(user);
        if (roleId is { } role) db.UserRoles.Add(new UserRole(id, role, Now));
        return user;
    }

    private static PersonalAccessToken AddToken(ReeveDbContext db, Guid userId, DateTimeOffset expiresAtUtc)
    {
        var token = PersonalAccessToken.Create(Guid.NewGuid(), userId, "Probe", Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), "probe123", Now, expiresAtUtc);
        db.PersonalAccessTokens.Add(token);
        return token;
    }

    private static LogicalDevice AddDevice(ReeveDbContext db)
    {
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var source = new DeviceSource(pluginId, Guid.NewGuid().ToString("N"), "Light", "test", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, Now);
        db.LogicalDevices.Add(device);
        return device;
    }

    private sealed class SnapshotPass : IAsyncDisposable
    {
        private readonly NpgsqlConnection connection;
        private readonly NpgsqlTransaction transaction;
        private readonly ServiceProvider services = ReconcileTestServices.Create();

        private SnapshotPass(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            this.connection = connection;
            this.transaction = transaction;
            Context = new ReconcileContext(
                AccessReconciler.Type, 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());
        }

        public ReconcileContext Context { get; }

        public static async Task<SnapshotPass> BeginAsync(ReeveDbContext source)
        {
            var connection = new NpgsqlConnection(source.Database.GetConnectionString());
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            {
                await readOnly.ExecuteNonQueryAsync();
            }

            return new SnapshotPass(connection, transaction);
        }

        public ReeveDbContext CreateReadContext() =>
            new ReconcileDbContextFactory(Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services).Create(Context);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}
