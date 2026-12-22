using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;

public static class MatterConfigGroup
{
    public static IServiceCollection AddMatterConfigGroup(this IServiceCollection services) => services
        .AddConfigSnapshot<MatterBridgeRows, MatterBridgeState>(
            ConfigGroup.Matter,
            (read, ct) => MatterBridgeStateLoader.LoadAsync(read.Db, ct),
            (rows, _) => MatterBridgeState.Build(rows))
        .AddConfigReaction<MatterBridgeState>(sp =>
        {
            var signal = sp.GetRequiredService<MatterBridgeStateSignal>();
            return (_, _) =>
            {
                signal.Raise();
                return Task.CompletedTask;
            };
        });
}
