using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.ClusterCapture;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class PluginPoolDefaultTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset Moment = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_second_default_row_is_refused_by_the_index()
    {
        var first = NewPoolId();
        var second = NewPoolId();
        try
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var one = new PluginPool(first, "One", "hash-one", Moment);
            one.MakeDefault();
            var two = new PluginPool(second, "Two", "hash-two", Moment);
            two.MakeDefault();
            db.PluginPools.AddRange(one, two);

            var save = () => db.SaveChangesAsync();

            var thrown = (await save.Should().ThrowAsync<DbUpdateException>()).Which;
            thrown.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be("ux_plugin_pools_single_default");
        }
        finally
        {
            await RemoveAsync(first, second);
        }
    }

    [Fact]
    public async Task Making_a_pool_the_default_moves_the_flag_and_appends_no_change_log_entry()
    {
        var first = NewPoolId();
        var second = NewPoolId();
        try
        {
            await using (var scope = world.Scope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                db.PluginPools.AddRange(new PluginPool(first, "One", "hash-one", Moment), new PluginPool(second, "Two", "hash-two", Moment));
                await db.SaveChangesAsync();
            }

            var captured = await world.CapturedAsync(async db =>
            {
                var service = PoolServiceRig.Create(db, new FixedClock());
                await service.SetDefaultAsync(Guid.NewGuid(), first);
                await service.SetDefaultAsync(Guid.NewGuid(), second);
            });

            captured.Should().BeEmpty("the default flag is not configuration the replicas keep in memory");
            (await DefaultsAsync(first, second)).Should().Equal(second);
        }
        finally
        {
            await RemoveAsync(first, second);
        }
    }

    [Fact]
    public async Task The_second_of_two_concurrent_sets_is_refused_with_the_default_changed_code_and_one_default_remains()
    {
        var first = NewPoolId();
        var second = NewPoolId();
        try
        {
            await using (var scope = world.Scope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                db.PluginPools.AddRange(new PluginPool(first, "One", "hash-one", Moment), new PluginPool(second, "Two", "hash-two", Moment));
                await db.SaveChangesAsync();
            }

            using var bothReady = new Barrier(2);
            var outcomes = await Task.WhenAll(SetAsync(first, bothReady), SetAsync(second, bothReady)).WaitAsync(HangGuard);

            outcomes.Count(outcome => outcome is null).Should().Be(1);
            outcomes.Single(outcome => outcome is not null)!.Code.Should().Be(PoolRequestRefusals.PoolDefaultChangedCode);
            (await DefaultsAsync(first, second)).Should().HaveCount(1);
        }
        finally
        {
            await RemoveAsync(first, second);
        }
    }

    private Task<Reeve.Application.Plugins.PluginPoolRefusedException?> SetAsync(string poolId, Barrier bothReady) =>
        Task.Run(async () =>
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var service = PoolServiceRig.Create(db, new MeetingClock(bothReady));
            try
            {
                await service.SetDefaultAsync(Guid.NewGuid(), poolId);
                return null;
            }
            catch (Reeve.Application.Plugins.PluginPoolRefusedException refused)
            {
                return refused;
            }
        });

    private async Task<List<string>> DefaultsAsync(params string[] poolIds)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginPools.AsNoTracking().Where(pool => poolIds.Contains(pool.Id) && pool.IsDefault).Select(pool => pool.Id).ToListAsync();
    }

    private async Task RemoveAsync(params string[] poolIds)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.PluginPools.Where(pool => poolIds.Contains(pool.Id)).ExecuteDeleteAsync();
    }

    private static string NewPoolId() => $"dflt-{Guid.NewGuid():N}"[..20];

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => Moment;
    }

    private sealed class MeetingClock(Barrier barrier) : ISystemClock
    {
        private int met;

        public DateTimeOffset UtcNow
        {
            get
            {
                if (Interlocked.Exchange(ref met, 1) == 0 && !barrier.SignalAndWait(HangGuard))
                {
                    throw new TimeoutException("The other set did not reach its save.");
                }

                return Moment;
            }
        }
    }
}
