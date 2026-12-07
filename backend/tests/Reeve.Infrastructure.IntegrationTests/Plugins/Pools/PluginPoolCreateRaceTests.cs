using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.IntegrationTests.ClusterCapture;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Application.Configuration;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class PluginPoolCreateRaceTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset Moment = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Two_creates_of_one_pool_id_that_both_passed_the_existence_check_answer_one_token_and_one_pool_exists()
    {
        var poolId = $"race-{Guid.NewGuid():N}"[..20];
        using var bothChecked = new Barrier(2);
        try
        {
            var first = CreateAsync(poolId, bothChecked);
            var second = CreateAsync(poolId, bothChecked);

            var outcomes = await Task.WhenAll(first, second).WaitAsync(HangGuard);

            outcomes.Count(outcome => outcome is null).Should().Be(1, "exactly one create is answered with a token");
            var refused = outcomes.Single(outcome => outcome is not null)!;
            refused.Code.Should().Be(PoolRequestRefusals.PoolExistsCode);
            refused.Message.Should().Be($"The pool '{poolId}' already exists.");
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            (await db.PluginPools.AsNoTracking().CountAsync(pool => pool.Id == poolId)).Should().Be(1);
            (await db.AuditEntries.AsNoTracking().CountAsync(entry => entry.EventType == PluginPoolService.CreatedAuditEvent && entry.MetadataJson!.Contains(poolId)))
                .Should().Be(1, "only the create that was answered left an audit entry");
        }
        finally
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            await db.PluginPools.Where(pool => pool.Id == poolId).ExecuteDeleteAsync();
            await db.AuditEntries.Where(entry => entry.MetadataJson!.Contains(poolId)).ExecuteDeleteAsync();
        }
    }

    private Task<PluginPoolRefusedException?> CreateAsync(string poolId, Barrier bothChecked) =>
        Task.Run(async () =>
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
            var service = new PluginPoolService(
                db, Substitute.For<IAuthorizationService>(), new MeetingClock(bothChecked), EmptyRegistry(),
                directory, Substitute.For<IConfigView<PluginTypeState>>(), DeploymentCapabilities.All, directory,
                Substitute.For<IExternalPoolSessions>(), Substitute.For<IOwnershipCoordinationMode>());
            try
            {
                await service.CreateAsync(Guid.NewGuid(), poolId, "Race");
                return null;
            }
            catch (PluginPoolRefusedException refused)
            {
                return refused;
            }
        });

    private static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));

    private sealed class MeetingClock(Barrier barrier) : ISystemClock
    {
        private int met;

        public DateTimeOffset UtcNow
        {
            get
            {
                if (Interlocked.Exchange(ref met, 1) == 0 && !barrier.SignalAndWait(HangGuard))
                {
                    throw new TimeoutException("The other create did not reach its save.");
                }

                return Moment;
            }
        }
    }
}
