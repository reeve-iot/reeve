using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Application.Abstractions;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Sync;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Api.IntegrationTests.IdleHome;

public sealed class IdleHomeFactory : ClusterAcceptanceFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Discovery:IntervalSeconds", "15");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<ISystemClock>();
            services.AddSingleton<ISystemClock, SystemClock>();
            services.AddMaintenanceStepOnRequest<CatalogueStep>(CatalogueStep.Name, TimeSpan.FromMinutes(30));
            services.AddSingleton<IRepositorySyncs, SyncedWithoutDownload>();
            services.RemoveAll<PluginPoolFollower>();
            services.AddSingleton<PluginPoolFollower>();
            services.AddSingleton<IDiscoveryProvider, UnknownDevicesInRange>();
        });
    }

    private sealed class UnknownDevicesInRange(IWorkloadDiscoveryCandidateSink sessions) : IDiscoveryProvider
    {
        private const int Devices = 5;
        private int signalStrength = -90;

        public string ProviderType => "ble";

        public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct)
        {
            var metadata = new Dictionary<string, object?> { ["name"] = "sensor", ["rssi"] = Interlocked.Increment(ref signalStrength) };
            for (var device = 0; device < Devices; device++)
            {
                sessions.TryEnqueue(new DiscoveryCandidateEnvelope(ProviderType, $"session-{device}", metadata, DateTimeOffset.UnixEpoch));
            }

            return Task.FromResult<IReadOnlyList<DiscoveredCandidate>>(
                [.. Enumerable.Range(0, Devices).Select(device => new DiscoveredCandidate(ProviderType, $"scan-{device}", null, metadata))]);
        }
    }

    private sealed class SyncedWithoutDownload(IServiceScopeFactory scopes) : IRepositorySyncs
    {
        public async Task<RepositorySyncResult> SyncAsync(
            RepositorySyncKind kind, Guid repositoryId, Guid? actorUserId, RepositorySyncTrigger trigger, CancellationToken cancellationToken)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var now = DateTimeOffset.UtcNow;
            await db.ResourceIndexes.Where(index => index.Id == repositoryId)
                .ExecuteUpdateAsync(update => update.SetProperty(index => index.LastSyncedAtUtc, now), cancellationToken);
            await db.PluginRepositories.Where(repository => repository.Id == repositoryId)
                .ExecuteUpdateAsync(update => update.SetProperty(repository => repository.LastSyncedAtUtc, now), cancellationToken);
            await db.BlueprintRepositories.Where(repository => repository.Id == repositoryId)
                .ExecuteUpdateAsync(update => update.SetProperty(repository => repository.LastFetchedUtc, now), cancellationToken);
            return new RepositorySyncResult.Synced();
        }

        public Task StartDueAsync() => Task.CompletedTask;
    }
}

[CollectionDefinition("IdleHome")]
public sealed class IdleHomeCollection : ICollectionFixture<IdleHomeFactory>;
