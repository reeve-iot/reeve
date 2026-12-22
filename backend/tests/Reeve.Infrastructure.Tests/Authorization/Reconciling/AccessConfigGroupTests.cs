using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Tests.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Authorization.Reconciling;

public sealed class AccessConfigGroupTests
{
    [Fact]
    public async Task A_change_tells_the_access_subscribers()
    {
        var changes = new DeviceAccessChangeSource();
        var signals = Channel.CreateUnbounded<string>();
        using var subscription = changes.Subscribe(() => signals.Writer.TryWrite("access"));
        await using var reaction = await RunningConfigReaction<AccessState>.StartAsync(State(), services => services
            .AddSingleton(changes).AddAccessConfigGroup());
        await signals.NextAsync();

        reaction.View.Set(State());

        (await signals.NextAsync()).Should().Be("access");
    }

    private static AccessState State() => AccessState.Build(new AccessRows([], [], [], [], []));
}
