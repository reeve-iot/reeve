using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Tests.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Authorization.Reconciling;

public sealed class AccessConfigGroupTests
{
    [Fact]
    public async Task A_change_requests_the_admin_recheck_and_tells_the_access_subscribers()
    {
        var recheck = new AdminPermissionRecheckNotifier();
        var changes = new DeviceAccessChangeSource();
        var signals = Channel.CreateUnbounded<string>();
        recheck.Requested += () => signals.Writer.TryWrite("recheck");
        using var subscription = changes.Subscribe(() => signals.Writer.TryWrite("access"));
        await using var reaction = await RunningConfigReaction<AccessState>.StartAsync(State(1), services => services
            .AddSingleton<IAdminPermissionRecheckNotifier>(recheck).AddSingleton(changes).AddAccessConfigGroup());
        string[] first = [await signals.NextAsync(), await signals.NextAsync()];

        reaction.View.Set(State(2));

        string[] second = [await signals.NextAsync(), await signals.NextAsync()];
        first.Should().BeEquivalentTo("recheck", "access");
        second.Should().BeEquivalentTo("recheck", "access");
    }

    private static AccessState State(long version) => AccessState.Build(new AccessRows([], [], [], [], []), version);
}
