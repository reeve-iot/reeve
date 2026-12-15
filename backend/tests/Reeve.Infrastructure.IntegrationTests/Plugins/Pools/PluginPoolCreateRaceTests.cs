using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Contracts;
using Reeve.Contracts.Applications;
using Reeve.Infrastructure.Applications;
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
    public async Task Two_deploys_of_one_pool_id_that_both_passed_the_existence_check_deploy_one_application_and_one_pool_exists()
    {
        var poolId = $"race-{Guid.NewGuid():N}"[..20];
        var actor = Guid.NewGuid();
        using var bothChecked = new Barrier(2);
        var applications = Substitute.For<IWorkloadApplicationService>();
        try
        {
            var first = DeployAsync(actor, poolId, bothChecked, applications);
            var second = DeployAsync(actor, poolId, bothChecked, applications);

            var outcomes = await Task.WhenAll(first, second).WaitAsync(HangGuard);

            outcomes.Count(outcome => outcome is null).Should().Be(1, "exactly one deploy is answered");
            await applications.ReceivedWithAnyArgs(1).DeployPluginPoolAsync(default, default, null!, default);
            var refused = outcomes.Single(outcome => outcome is not null)!;
            refused.Code.Should().Be(PoolRequestRefusals.PoolExistsCode);
            refused.Message.Should().Be($"The pool '{poolId}' already exists.");
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            (await db.PluginPools.AsNoTracking().CountAsync(pool => pool.Id == poolId)).Should().Be(1);
            (await db.AuditEntries.AsNoTracking().CountAsync(entry => entry.EventType == PluginPoolService.CreatedAuditEvent && entry.UserId == actor))
                .Should().Be(1, "only the deploy that was answered left an audit entry");
        }
        finally
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginPools.RemoveRange(await db.PluginPools.Where(pool => pool.Id == poolId).ToListAsync());
            await db.SaveChangesAsync();
            await db.AuditEntries.Where(entry => entry.EventType == PluginPoolService.CreatedAuditEvent && entry.UserId == actor).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task A_failed_deploy_leaves_the_pool_that_replaced_its_row_before_the_cleanup_deleted_it()
    {
        var poolId = $"swap-{Guid.NewGuid():N}"[..20];
        var replacement = Guid.NewGuid();
        var applications = Substitute.For<IWorkloadApplicationService>();
        applications.DeployPluginPoolAsync(default, default, null!, default)
            .ReturnsForAnyArgs<Task<ApplicationDto>>(_ => throw new ApplicationRefusedException(ApplicationRefusedException.Invalid, "refused"));
        try
        {
            await using var scope = world.Scope();
            var options = new DbContextOptionsBuilder<ReeveDbContext>(scope.ServiceProvider.GetRequiredService<DbContextOptions<ReeveDbContext>>())
                .AddInterceptors(new RivalBeforeThePoolIsDeleted(() => ReplaceAsync(poolId, replacement)))
                .Options;
            await using var db = new ReeveDbContext(options);
            var service = PoolServiceRig.Create(db, new FixedClock(), applications: applications);

            var act = () => service.DeployAsync(
                Guid.NewGuid(), new PluginPoolDeployRequest { Id = poolId, Name = "Swap", RequirementsFingerprint = "fingerprint" });

            await act.Should().ThrowAsync<ApplicationRefusedException>().WaitAsync(HangGuard);
            await using var check = world.Scope();
            var rows = await check.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginPools.AsNoTracking()
                .Where(pool => pool.Id == poolId).ToListAsync();
            rows.Should().ContainSingle().Which.ApplicationId.Should().Be(replacement);
        }
        finally
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginPools.RemoveRange(await db.PluginPools.Where(pool => pool.Id == poolId).ToListAsync());
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task A_delete_whose_row_a_failed_deploy_removed_first_completes_audits_once_and_closes_the_session()
    {
        var poolId = $"gone-{Guid.NewGuid():N}"[..20];
        var actor = Guid.NewGuid();
        await using (var seed = world.Scope())
        {
            var seeded = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            seeded.PluginPools.Add(PluginPool.ForApplication(poolId, "Gone", "hash", "protected", Guid.NewGuid(), Moment));
            await seeded.SaveChangesAsync();
        }

        var applications = Substitute.For<IWorkloadApplicationService>();
        applications.RemovePluginPoolAsync(default, default, null!, default).ReturnsForAnyArgs(async call =>
        {
            await call.ArgAt<Func<CancellationToken, Task>>(2)(CancellationToken.None);
            return true;
        });
        var sessions = Substitute.For<IExternalPoolSessions>();
        try
        {
            await using var scope = world.Scope();
            var options = new DbContextOptionsBuilder<ReeveDbContext>(scope.ServiceProvider.GetRequiredService<DbContextOptions<ReeveDbContext>>())
                .AddInterceptors(new RivalBeforeThePoolIsDeleted(() => RemoveAsync(poolId)))
                .Options;
            await using var db = new ReeveDbContext(options);
            var service = PoolServiceRig.Create(db, new FixedClock(), applications: applications, sessions: sessions);

            await service.DeleteAsync(actor, poolId).WaitAsync(HangGuard);

            await using var check = world.Scope();
            var read = check.ServiceProvider.GetRequiredService<ReeveDbContext>();
            (await read.PluginPools.AsNoTracking().AnyAsync(pool => pool.Id == poolId)).Should().BeFalse();
            (await read.AuditEntries.AsNoTracking().Where(entry => entry.UserId == actor).Select(entry => entry.EventType).ToListAsync())
                .Should().Equal(PluginPoolService.DeletedAuditEvent);
            await sessions.Received(1).CloseAsync(poolId, PluginPoolService.DeletedCloseReason);
        }
        finally
        {
            await using var scope = world.Scope();
            await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().AuditEntries.Where(entry => entry.UserId == actor).ExecuteDeleteAsync();
        }
    }

    private async Task RemoveAsync(string poolId)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPools.Remove(await db.PluginPools.SingleAsync(pool => pool.Id == poolId));
        await db.SaveChangesAsync();
    }

    private async Task ReplaceAsync(string poolId, Guid applicationId)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPools.Remove(await db.PluginPools.SingleAsync(pool => pool.Id == poolId));
        await db.SaveChangesAsync();
        db.PluginPools.Add(PluginPool.ForApplication(poolId, "Replacement", "hash", "protected", applicationId, Moment));
        await db.SaveChangesAsync();
    }

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => Moment;
    }

    private sealed class RivalBeforeThePoolIsDeleted(Func<Task> rival) : SaveChangesInterceptor
    {
        private int fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var deletesAPool = eventData.Context!.ChangeTracker.Entries<PluginPool>().Any(entry => entry.State == EntityState.Deleted);
            if (deletesAPool && Interlocked.Exchange(ref fired, 1) == 0)
            {
                await rival();
            }

            return result;
        }
    }

    private Task<PluginPoolRefusedException?> DeployAsync(
        Guid actor, string poolId, Barrier bothChecked, IWorkloadApplicationService applications) =>
        Task.Run(async () =>
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var service = PoolServiceRig.Create(db, new MeetingClock(bothChecked), applications: applications);
            try
            {
                await service.DeployAsync(
                    actor, new PluginPoolDeployRequest { Id = poolId, Name = "Race", RequirementsFingerprint = "fingerprint" });
                return null;
            }
            catch (PluginPoolRefusedException refused)
            {
                return refused;
            }
        });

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
