using AwesomeAssertions;
using Reeve.Api.Hubs;
using Reeve.Application.Authentication;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authorization.Reconciling;

namespace Reeve.Api.Tests.Hubs;

public sealed class SocketAccessRecheckServiceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private readonly AdminConnectionRegistry adminConnections = new();
    private readonly DeviceConnectionRegistry deviceConnections = new();
    private readonly CredentialConnectionRegistry connections = new();
    private readonly SwitchableAccess access = new();
    private readonly SocketAccessRecheckService service;
    private readonly Guid userId = Guid.NewGuid();

    public SocketAccessRecheckServiceTests() => service = new SocketAccessRecheckService(adminConnections, deviceConnections, connections, access);

    public async ValueTask InitializeAsync()
    {
        await service.StartAsync(CancellationToken.None);
        await access.Subscribed.WaitAsync(Wait);
    }

    public async ValueTask DisposeAsync()
    {
        await service.StopAsync(CancellationToken.None);
        service.Dispose();
    }

    [Fact]
    public async Task An_access_change_takes_the_connection_out_of_the_admin_group_it_may_no_longer_see()
    {
        var left = ConnectAdmin(PermissionCodes.HomeManage, PermissionCodes.IntegrationsManage);

        access.Publish(State(UserStatus.Active, PermissionCodes.HomeManage));

        (await left.WaitAsync(Wait)).Should().Be(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage));
        adminConnections.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_requested_check_works_from_the_current_access_without_a_change()
    {
        access.State = State(UserStatus.Active, PermissionCodes.HomeManage);
        var left = ConnectAdmin(PermissionCodes.HomeManage, PermissionCodes.IntegrationsManage);

        service.Request();

        (await left.WaitAsync(Wait)).Should().Be(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage));
    }

    [Fact]
    public async Task An_access_change_closes_every_socket_of_a_user_who_is_no_longer_active_and_no_other()
    {
        var other = Guid.NewGuid();
        var closed = new List<string>();
        connections.Add("session", new HubCredential(userId, HubCredentialKind.Session, "session"), () => closed.Add("session"));
        connections.Add("token", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, "token"), () => closed.Add("token"));
        connections.AddUserOnly("camera", userId, () => closed.Add("camera"));
        connections.Add("other", new HubCredential(other, HubCredentialKind.Session, "other"), () => closed.Add("other"));
        var left = ConnectAdmin(PermissionCodes.HomeManage);

        access.Publish(State([(userId, UserStatus.Disabled), (other, UserStatus.Active)], (userId, PermissionCodes.HomeManage)));

        await left.WaitAsync(Wait);
        closed.Should().BeEquivalentTo("session", "token", "camera");
    }

    [Fact]
    public async Task A_user_the_access_state_does_not_know_yet_keeps_the_socket_and_the_groups()
    {
        var closed = false;
        connections.Add("new", new HubCredential(userId, HubCredentialKind.Session, "new"), () => closed = true);
        var left = ConnectAdmin(PermissionCodes.HomeManage);
        access.State = State([]);

        await service.RecheckAsync();

        closed.Should().BeFalse();
        left.IsCompleted.Should().BeFalse();
        adminConnections.Count.Should().Be(1);
    }

    private Task<string> ConnectAdmin(params string[] held)
    {
        var left = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        adminConnections.Add(userId, "admin", held.ToHashSet(StringComparer.Ordinal), _ => Task.CompletedTask,
            group => { left.TrySetResult(group); return Task.CompletedTask; });
        return left.Task;
    }

    private AccessState State(UserStatus status, params string[] codes) =>
        State([(userId, status)], codes.Select(code => (userId, code)).ToArray());

    private static AccessState State((Guid, UserStatus)[] users, params (Guid, string)[] codes) =>
        AccessState.Build(new AccessRows(users, codes, [], [], []));

    private sealed class SwitchableAccess : IConfigView<AccessState>
    {
        private readonly TaskCompletionSource subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? changed;

        public Task Subscribed => subscribed.Task;

        public AccessState? State { get; set; }

        public AccessState Current => State ?? throw new InvalidOperationException("No access state was published.");

        public AccessState? TryGet() => State;

        public event Action? Changed
        {
            add { changed += value; subscribed.TrySetResult(); }
            remove => changed -= value;
        }

        public void Publish(AccessState state)
        {
            State = state;
            changed?.Invoke();
        }
    }
}
