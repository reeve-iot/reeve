using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Api.IntegrationTests.ClusterHost.Automations;

internal static class LongBackstopTriggerHost
{
    private static readonly TimeSpan Backstop = TimeSpan.FromMinutes(10);

    public static void Install(IServiceCollection services)
    {
        UnitKinds.Remove(services, kind => kind == TriggerHostOwnedUnit.Key);
        services.AddReeveUnit<LongBackstopUnit>(TriggerHostOwnedUnit.Key, SafeModeCapability.NotInSafeMode);
    }

    internal sealed class LongBackstopUnit(TriggerSyncRunner runner) : IOwnedUnit
    {
        private CancellationTokenSource? cts;
        private Task? loop;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (loop is not null)
                return Task.CompletedTask;

            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = cts.Token;
            loop = Task.Run(() => runner.RunSyncLoopAsync(includeLeaderOwned: true, Backstop, token), token);
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (cts is null)
                return;

            await cts.CancelAsync();
            try
            {
                await loop!;
            }
            catch (OperationCanceledException)
            {
            }

            cts.Dispose();
            cts = null;
            loop = null;
            await runner.StopLeaderOwnedTriggersAsync();
        }
    }
}
