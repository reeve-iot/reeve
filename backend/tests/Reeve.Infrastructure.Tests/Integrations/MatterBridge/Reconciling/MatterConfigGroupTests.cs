using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Tests.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge.Reconciling;

public sealed class MatterConfigGroupTests
{
    [Fact]
    public async Task A_change_raises_the_bridge_signal()
    {
        var signal = new MatterBridgeStateSignal();
        var raised = Channel.CreateUnbounded<bool>();
        using var subscription = signal.Subscribe(() => raised.Writer.TryWrite(true));
        await using var reaction = await RunningConfigReaction<MatterBridgeState>.StartAsync(
            State(), services => services.AddSingleton(signal).AddMatterConfigGroup());
        await raised.NextAsync();

        reaction.View.Set(State());

        await raised.NextAsync();
    }

    private static MatterBridgeState State() => MatterBridgeState.Build(new MatterBridgeRows(null, [], []));
}
