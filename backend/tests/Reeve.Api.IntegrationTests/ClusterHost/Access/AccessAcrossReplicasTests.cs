using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Contracts.Changes;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Devices;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.ClusterHost.Access;

[Collection("IntegrationTests")]
public sealed class AccessAcrossReplicasTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient host;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public AccessAcrossReplicasTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        host = factory.CreateClient();
    }

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Fact]
    public async Task A_role_permission_removed_on_the_host_is_refused_on_the_replica()
    {
        var world = await PrepareAsync();
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        (await DeviceStatusAsync(replica, world.Member, world.Device)).Should().Be(HttpStatusCode.OK);

        (await AsAsync(world.Admin, () => host.PutAsJsonAsync($"api/admin/roles/{world.Role}",
            new UpdateAdminRoleRequest("Access viewers", "Views devices", [])))).EnsureSuccessStatusCode();
        await factory.AwaitAppliedAsync(replica.Services);

        (await DeviceStatusAsync(replica, world.Member, world.Device)).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_hidden_override_set_on_the_host_hides_the_device_on_the_replica()
    {
        var world = await PrepareAsync();
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        (await DeviceStatusAsync(replica, world.Member, world.Device)).Should().Be(HttpStatusCode.OK);

        (await HideAsync(world, world.Member, world.Device)).EnsureSuccessStatusCode();
        await factory.AwaitAppliedAsync(replica.Services);

        (await DeviceStatusAsync(replica, world.Member, world.Device)).Should().Be(HttpStatusCode.NotFound);
        (await DeviceStatusAsync(replica, world.Other, world.Device)).Should().Be(HttpStatusCode.OK, "the override names one user");
    }

    [Fact]
    public async Task A_time_window_set_on_the_host_restricts_the_device_on_the_replica()
    {
        var world = await PrepareAsync();
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        (await DeviceStatusAsync(replica, world.Member, world.Device)).Should().Be(HttpStatusCode.OK);
        var otherDay = (DayOfWeek)(((int)factory.Clock.UtcNow.DayOfWeek + 3) % 7);

        (await AsAsync(world.Admin, () => host.PutAsJsonAsync($"api/admin/users/{world.Member}/device-access/{world.Device}/time-windows",
            new SetDeviceAccessTimeWindowsRequest([new DeviceAccessTimeWindowRequest(otherDay.ToString(), "00:00", "23:59")])))).EnsureSuccessStatusCode();
        await factory.AwaitAppliedAsync(replica.Services);

        (await DeviceStatusAsync(replica, world.Member, world.Device)).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_user_disabled_on_the_host_leaves_the_replicas_audience()
    {
        var world = await PrepareAsync();
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        var viewers = replica.Services.GetRequiredService<IDeviceViewerSnapshotProvider>();
        viewers.TryGetViewers(world.Device)!.UserIds.Should().Contain(world.Member);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var user = await db.Users.SingleAsync(entity => entity.Id == world.Member);
            user.SetStatus(UserStatus.Disabled);
            await db.SaveChangesAsync();
        }
        await factory.AwaitAppliedAsync(replica.Services);

        var after = viewers.TryGetViewers(world.Device)!.UserIds;
        after.Should().NotContain(world.Member);
        after.Should().Contain(world.Other);
    }

    [Fact]
    public async Task A_push_on_the_replica_after_a_hide_reaches_only_the_new_audience()
    {
        var world = await PrepareAsync();

        var (member, other) = await PushAfterAsync(world, async () =>
            (await HideAsync(world, world.Member, world.Device)).EnsureSuccessStatusCode());

        member.Should().Equal(world.Device);
        other.Should().Equal(world.Device, world.Device, world.Device);
    }

    [Fact]
    public async Task A_push_on_the_replica_after_a_disable_reaches_only_the_new_audience()
    {
        var world = await PrepareAsync();

        var (member, other) = await PushAfterAsync(world, () => DisableMemberAsync(world, world.Member));

        member.Should().Equal(world.Device);
        other.Should().Equal(world.Device, world.Device, world.Device);
    }

    [Fact]
    public async Task A_role_change_written_outside_a_request_reaches_the_replicas_group_recheck()
    {
        await factory.ResetDatabaseAsync();
        var devicesView = SeedIds.PermissionDevicesViewId;
        var role = await SeedRoleAsync("Home viewers", devicesView);
        var user = await factory.CreateUserAsync($"recheck-{Guid.NewGuid():N}", role);
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        var registry = replica.Services.GetRequiredService<DeviceConnectionRegistry>();
        var hub = replica.Services.GetRequiredService<IHubContext<DeviceUpdatesHub>>();
        const string probe = "RecheckProbe";
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TestAuthHandler.UserId = user;
        await using var connection = new HubConnectionBuilder()
            .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options => options.UseTestServer(replica.Server))
            .Build();
        connection.On(probe, () => joined.TrySetResult());
        await connection.StartAsync();
        await EventuallyAsync(() => registry.Count == 1);
        var homeManage = await PermissionIdAsync(PermissionCodes.HomeManage);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.RolePermissions.Add(new RolePermission(role, homeManage));
            await db.SaveChangesAsync();
        }

        await EventuallyAsync(() =>
        {
            _ = hub.Clients.Group(ChangeGroups.Kind(ChangeKind.ObjectStorage)).SendAsync(probe);
            return joined.Task.IsCompleted;
        });
    }

    internal sealed record World(Guid Admin, Guid Role, Guid Member, Guid Other, Guid Device);

    private Task<World> PrepareAsync() => PrepareAsync(factory);

    internal static async Task<World> PrepareAsync(ReeveApiFactory factory)
    {
        await factory.ResetDatabaseAsync();
        var admin = await factory.CreateUserAsync($"access-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var role = await SeedRoleAsync(factory, "Access viewers", SeedIds.PermissionDevicesViewId);
        var member = await factory.CreateUserAsync($"access-member-{Guid.NewGuid():N}", role);
        var other = await factory.CreateUserAsync($"access-other-{Guid.NewGuid():N}", role);
        var device = await factory.CreateDeviceAsync($"access-{Guid.NewGuid():N}", "Lamp", null, controllable: false);
        await factory.AwaitAppliedAsync();
        return new World(admin, role, member, other, device);
    }

    private Task<Guid> SeedRoleAsync(string name, Guid permissionId) => SeedRoleAsync(factory, name, permissionId);

    private static async Task<Guid> SeedRoleAsync(ReeveApiFactory factory, string name, Guid permissionId)
    {
        var role = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.Roles.Add(new Role(role, name, "Test role", false));
            db.RolePermissions.Add(new RolePermission(role, permissionId));
            await db.SaveChangesAsync();
        }

        await factory.AwaitAppliedAsync();
        return role;
    }

    private async Task<Guid> PermissionIdAsync(string code)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.Permissions.Where(permission => permission.Code == code).Select(permission => permission.Id).SingleAsync();
    }

    private Task<HttpResponseMessage> HideAsync(World world, Guid user, Guid device) =>
        AsAsync(world.Admin, () => host.PutAsJsonAsync($"api/admin/users/{user}/device-access/{device}", new UpdateUserDeviceAccessRequest("Hidden")));

    private async Task DisableMemberAsync(World world, Guid user)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var member = await db.Users.SingleAsync(entity => entity.Id == user);
        member.SetStatus(UserStatus.Disabled);
        await db.SaveChangesAsync();
    }

    internal static async Task<HttpStatusCode> DeviceStatusAsync(ReplicaHost replica, Guid user, Guid device)
    {
        using var response = await AsAsync(user, () => replica.Client.GetAsync($"api/logical-devices/{device}"));
        return response.StatusCode;
    }

    internal static async Task<HttpResponseMessage> AsAsync(Guid user, Func<Task<HttpResponseMessage>> call)
    {
        var previous = TestAuthHandler.UserId;
        TestAuthHandler.UserId = user;
        try
        {
            return await call();
        }
        finally
        {
            TestAuthHandler.UserId = previous;
        }
    }

    private async Task<(List<Guid> Member, List<Guid> Other)> PushAfterAsync(World world, Func<Task> change)
    {
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        var notifier = new SignalRDeviceRealtimeNotifier(
            replica.Services.GetRequiredService<IHubContext<DeviceUpdatesHub>>(),
            replica.Services.GetRequiredService<IDeviceViewerSnapshotProvider>(),
            replica.Services.GetRequiredService<DomainMetrics>());
        var member = new List<Guid>();
        var other = new List<Guid>();
        await using var memberConnection = await ConnectAsync(replica, world.Member, member);
        await using var otherConnection = await ConnectAsync(replica, world.Other, other);

        await notifier.NotifyDeviceStateChangedAsync(StateChanged(world.Device));
        await EventuallyAsync(() => Count(member) == 1 && Count(other) == 1);

        await change();
        await factory.AwaitAppliedAsync(replica.Services);
        await notifier.NotifyDeviceStateChangedAsync(StateChanged(world.Device));
        await notifier.NotifyDeviceStateChangedAsync(StateChanged(world.Device));
        await EventuallyAsync(() => Count(other) == 3);
        await Task.Delay(TimeSpan.FromMilliseconds(300));

        return (Snapshot(member), Snapshot(other));
    }

    private static async Task<HubConnection> ConnectAsync(ReplicaHost replica, Guid user, List<Guid> received)
    {
        var previous = TestAuthHandler.UserId;
        TestAuthHandler.UserId = user;
        try
        {
            var connection = new HubConnectionBuilder()
                .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options => options.UseTestServer(replica.Server))
                .Build();
            connection.On<DeviceStateChangedEvent>(DeviceUpdatesHub.DeviceStateChangedMethod, payload =>
            {
                lock (received) received.Add(payload.DeviceId);
            });
            await connection.StartAsync();
            await connection.InvokeAsync("SetDeviceStream", true);
            return connection;
        }
        finally
        {
            TestAuthHandler.UserId = previous;
        }
    }

    private static int Count(List<Guid> received) => Snapshot(received).Count;

    private static List<Guid> Snapshot(List<Guid> received)
    {
        lock (received) return [.. received];
    }

    private static DeviceStateChangedEvent StateChanged(Guid device)
    {
        var now = DateTimeOffset.UtcNow;
        return new DeviceStateChangedEvent(device, JsonElement.Parse("{\"on\":true}"), now, now, "Fresh");
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(ReplicaHost.Wait);
        try
        {
            while (!condition()) await Task.Delay(TimeSpan.FromMilliseconds(25), bound.Token);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            throw new TimeoutException("The replica condition was not reached before the wait expired.");
        }
    }
}
