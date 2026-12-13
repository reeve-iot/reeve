using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using System.Data.Common;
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

    [Fact]
    public async Task A_default_change_that_loses_to_the_delete_of_the_target_names_the_target_as_unknown()
    {
        var first = NewPoolId();
        var second = NewPoolId();
        try
        {
            await AddPoolsAsync([first, second]);

            var refused = await SetDefaultAfterRivalAsync(second, () => DeleteAsync(second));

            refused!.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
            refused.Message.Should().Contain($"'{second}'");
            (await DefaultsAsync(first, second)).Should().BeEmpty();
        }
        finally
        {
            await RemoveAsync(first, second);
        }
    }

    [Fact]
    public async Task A_default_change_whose_previous_default_is_deleted_meanwhile_names_the_previous_default_as_unknown()
    {
        var previous = NewPoolId();
        var target = NewPoolId();
        try
        {
            await AddPoolsAsync([previous, target], defaultId: previous);

            var refused = await SetDefaultAfterRivalAsync(target, () => DeleteAsync(previous));

            refused!.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
            refused.Message.Should().Contain($"'{previous}'").And.NotContain($"'{target}'");
            (await DefaultsAsync(previous, target)).Should().BeEmpty();
        }
        finally
        {
            await RemoveAsync(previous, target);
        }
    }

    [Fact]
    public async Task A_default_clear_that_loses_to_the_delete_of_the_pool_answers_pool_unknown()
    {
        var only = NewPoolId();
        try
        {
            await AddPoolsAsync([only], defaultId: only);
            await using var scope = world.Scope();
            var options = new DbContextOptionsBuilder<ReeveDbContext>(scope.ServiceProvider.GetRequiredService<DbContextOptions<ReeveDbContext>>())
                .AddInterceptors(new RivalBeforeFirstSave(() => DeleteAsync(only)))
                .Options;
            await using var db = new ReeveDbContext(options);
            var service = PoolServiceRig.Create(db, new FixedClock());

            var act = () => service.ClearDefaultAsync(Guid.NewGuid(), only);

            (await act.Should().ThrowAsync<Reeve.Application.Plugins.PluginPoolRefusedException>()).Which.Code
                .Should().Be(PoolRequestRefusals.PoolUnknownCode);
        }
        finally
        {
            await RemoveAsync(only);
        }
    }

    [Fact]
    public async Task A_pool_that_became_the_default_after_it_was_read_is_a_no_op_and_audits_no_change_from_itself()
    {
        var first = NewPoolId();
        var second = NewPoolId();
        try
        {
            await AddPoolsAsync([first, second]);

            await using (var requestScope = world.Scope())
            {
                var options = new DbContextOptionsBuilder<ReeveDbContext>(requestScope.ServiceProvider.GetRequiredService<DbContextOptions<ReeveDbContext>>())
                    .AddInterceptors(new RivalAfterTransactionStarts(() => MakeDefaultAsync(second)))
                    .Options;
                await using var requestDb = new ReeveDbContext(options);

                await PoolServiceRig.Create(requestDb, new FixedClock()).SetDefaultAsync(Guid.NewGuid(), second);
            }

            (await DefaultsAsync(first, second)).Should().Equal(second);
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var defaultSetEntries = await db.AuditEntries.AsNoTracking()
                .Where(entry => entry.EventType == PluginPoolService.DefaultSetAuditEvent)
                .ToListAsync();
            defaultSetEntries
                .Count(entry => entry.MetadataJson != null && entry.MetadataJson.Contains(first) && entry.MetadataJson.Contains(second))
                .Should().Be(0);
        }
        finally
        {
            await RemoveAsync(first, second);
        }
    }

    private async Task<Reeve.Application.Plugins.PluginPoolRefusedException?> SetDefaultAfterRivalAsync(
        string poolId, Func<Task> rival)
    {
        await using var scope = world.Scope();
        var options = new DbContextOptionsBuilder<ReeveDbContext>(scope.ServiceProvider.GetRequiredService<DbContextOptions<ReeveDbContext>>())
            .AddInterceptors(new RivalBeforeFirstSave(rival))
            .Options;
        await using var db = new ReeveDbContext(options);
        var service = PoolServiceRig.Create(db, new FixedClock());
        try
        {
            await service.SetDefaultAsync(Guid.NewGuid(), poolId);
            return null;
        }
        catch (Reeve.Application.Plugins.PluginPoolRefusedException refused)
        {
            return refused;
        }
    }

    private async Task AddPoolsAsync(string[] poolIds, string? defaultId = null)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        foreach (var poolId in poolIds)
        {
            var pool = new PluginPool(poolId, poolId, "hash", Moment);
            if (poolId == defaultId)
            {
                pool.MakeDefault();
            }

            db.PluginPools.Add(pool);
        }

        await db.SaveChangesAsync();
    }

    private async Task DeleteAsync(string poolId)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPools.RemoveRange(await db.PluginPools.Where(pool => pool.Id == poolId).ToListAsync());
        await db.SaveChangesAsync();
    }

    private async Task MakeDefaultAsync(string poolId)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.PluginPools.Where(pool => pool.IsDefault).ExecuteUpdateAsync(set => set.SetProperty(pool => pool.IsDefault, false));
        await db.PluginPools.Where(pool => pool.Id == poolId).ExecuteUpdateAsync(set => set.SetProperty(pool => pool.IsDefault, true));
    }

    private sealed class RivalAfterTransactionStarts(Func<Task> rival) : DbTransactionInterceptor
    {
        private int fired;

        public override async ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref fired, 1) == 0)
            {
                await rival();
            }

            return result;
        }
    }

    private sealed class RivalBeforeFirstSave(Func<Task> rival) : SaveChangesInterceptor
    {
        private int fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref fired, 1) == 0)
            {
                await rival();
            }

            return result;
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
        db.PluginPools.RemoveRange(await db.PluginPools.Where(pool => poolIds.Contains(pool.Id)).ToListAsync());
        await db.SaveChangesAsync();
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
