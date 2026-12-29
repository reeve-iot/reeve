using AwesomeAssertions;
using Reeve.Api.Hubs;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Tests.Hubs;

public sealed class AdminConnectionRegistryTests
{
    private readonly AdminConnectionRegistry registry = new();
    private readonly List<string> joined = [];
    private readonly List<string> left = [];

    [Fact]
    public async Task A_user_who_loses_one_permission_leaves_only_that_permissions_group()
    {
        Connect(Guid.NewGuid(), PermissionCodes.HomeManage, PermissionCodes.IntegrationsManage);

        await registry.RecheckAsync(_ => Codes(PermissionCodes.HomeManage));

        left.Should().BeEquivalentTo(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage), AdminHubGroups.IntegrationViewers);
        registry.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_manager_who_stays_a_viewer_keeps_receiving_what_viewers_receive()
    {
        Connect(Guid.NewGuid(), PermissionCodes.IntegrationsManage);

        await registry.RecheckAsync(_ => Codes(PermissionCodes.IntegrationsView));

        joined.Should().Equal(AdminHubGroups.Permission(PermissionCodes.IntegrationsView));
        left.Should().Equal(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage));
    }

    [Fact]
    public async Task A_user_who_gains_a_permission_while_connected_joins_that_permissions_group_and_keeps_the_rest()
    {
        Connect(Guid.NewGuid(), PermissionCodes.HomeManage);

        await registry.RecheckAsync(_ => Codes(PermissionCodes.HomeManage, PermissionCodes.EgressView));

        joined.Should().Equal(AdminHubGroups.Permission(PermissionCodes.EgressView));
        left.Should().BeEmpty();
    }

    [Fact]
    public async Task A_user_who_loses_every_permission_leaves_every_group_including_their_own()
    {
        var user = Guid.NewGuid();
        Connect(user, PermissionCodes.HomeManage, PermissionCodes.DevicesManage);

        await registry.RecheckAsync(_ => Codes());

        left.Should().BeEquivalentTo([AdminHubGroups.Permission(PermissionCodes.HomeManage), AdminHubGroups.Permission(PermissionCodes.DevicesManage), AdminHubGroups.User(user)]);
        registry.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_user_who_loses_the_last_subject_permission_leaves_their_own_group_but_keeps_the_others()
    {
        var user = Guid.NewGuid();
        Connect(user, PermissionCodes.HomeManage, PermissionCodes.DevicesManage);

        await registry.RecheckAsync(_ => Codes(PermissionCodes.HomeManage));

        left.Should().BeEquivalentTo([AdminHubGroups.Permission(PermissionCodes.DevicesManage), AdminHubGroups.User(user)]);
        registry.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_user_whose_permissions_are_unknown_keeps_every_group()
    {
        Connect(Guid.NewGuid(), PermissionCodes.HomeManage);

        await registry.RecheckAsync(_ => null);

        left.Should().BeEmpty();
        registry.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_group_change_that_fails_spares_no_other_connection_and_is_tried_again_at_the_next_check()
    {
        var fails = true;
        registry.Add(Guid.NewGuid(), "failing", Codes(PermissionCodes.HomeManage), _ => Task.CompletedTask,
            _ => fails ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask);
        Connect(Guid.NewGuid(), PermissionCodes.IntegrationsManage);

        await registry.RecheckAsync(_ => Codes());

        left.Should().BeEquivalentTo(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage), AdminHubGroups.IntegrationViewers);
        registry.Count.Should().Be(1);

        fails = false;
        await registry.RecheckAsync(_ => Codes());

        registry.Count.Should().Be(0);
    }

    private void Connect(Guid userId, params string[] held) => registry.Add(userId, "connection", Codes(held),
        group => { joined.Add(group); return Task.CompletedTask; },
        group => { left.Add(group); return Task.CompletedTask; });

    private static HashSet<string> Codes(params string[] codes) => new(codes, StringComparer.Ordinal);
}
