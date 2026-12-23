using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "StaleOwnerFencedWrite")]
public sealed class StaleOwnerFencedWriteTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ReadmissionBound = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan StaleInterval = TimeSpan.FromMilliseconds(250);

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_fenced_owners_writes_are_refused_its_unit_moves_within_the_fence_bound_and_its_readmission_does_not_resume_it()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, "stale-owner");
        await CreateWriteTableAsync();
        StaleChain? chain = null;
        Exception? failure = null;
        try
        {
            var holder = await UnitKinds.WaitForHolderAsync(factory.Hosts, UnitJournal.Kind);
            var cluster = holder.GetRequiredService<IOptions<ClusterOptions>>().Value;
            var old = await factory.Journal.RunningOnAsync(cluster.ReplicaId!);
            var heldBefore = await UnitKinds.OwnedByAsync(holder);
            var bound = cluster.RenewTimeout + (3 * cluster.PlacementInterval) + cluster.FencedTransactionTimeout;

            await using var rejoinBar = await RejoinBar.RaiseAsync(factory, holder);
            chain = new StaleChain(holder, old, OpenTransactionsAsync);
            var refused = chain.RunUntilRefusedAsync(StaleInterval);
            await chain.FirstOpened.WaitAsync(Overrun);
            await ClusterAcceptanceFactory.FenceAsync(holder);
            await refused.WaitAsync(Overrun);
            await Waits.UntilAsync(() => old.StoppingAt is not null, "fence step 0 stopped the holder's unit");
            var stoppedAt = old.StoppingAt!.Value;
            var stale = chain.Open ?? throw new InvalidOperationException("No stale transaction was begun before fence step 0.");
            chain.OpenAtRefusal.Should().Be(1, "the last stale transaction is open across fence step 0");

            old.Context.Invoking(context => context.EnsureOwner()).Should().Throw<OwnershipLostException>("the check refuses from fence step 0");
            await AssertBeginRefusedAsync(holder, old, "a fenced transaction is refused at its begin from fence step 0");

            var next = await factory.Journal.NextAfterAsync(old, bound + Overrun);
            Stopwatch.GetElapsedTime(stoppedAt, next.AcquiredAt).Should().BeLessThanOrEqualTo(
                bound, "a fenced owner that reaches the database releases its lease at once instead of letting it run out");
            next.AcquiredAt.Should().BeGreaterThan(stoppedAt, "the peer takes the unit over only after fence step 0");
            Stopwatch.GetElapsedTime(chain.BegunAt, next.AcquiredAt).Should().BeGreaterThanOrEqualTo(
                cluster.FencedTransactionTimeout, "the takeover waited on the stale transaction's FOR SHARE until the server ended it");
            next.ReplicaId.Should().NotBe(old.ReplicaId);
            next.Token.Should().BeGreaterThan(old.Token);

            await stale.Invoking(transaction => transaction.CommitAsync(CancellationToken.None)).Should().ThrowAsync<Exception>(
                "the stale owner's transaction is refused at its commit");
            (await RowsOfAsync(old.Token)).Should().Be(0, "nothing the stale owner wrote landed");

            var nextHost = factory.Hosts.Single(host => ReplicaIdOf(host) == next.ReplicaId);
            var freshMarker = Guid.NewGuid();
            await using (var freshScope = nextHost.CreateAsyncScope())
            {
                var freshDb = freshScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                await using var fresh = await next.Context.BeginFencedTransactionAsync(freshDb);
                await InsertAsync(freshDb, freshMarker, next.Token);
                await fresh.CommitAsync();
            }

            (await MarkerExistsAsync(freshMarker)).Should().BeTrue("the new owner's fenced write commits, so the refusal above was the fence's");

            await Waits.UntilAsync(
                () => UnitKinds.RunOnAnyOfAsync([.. factory.Hosts.Where(host => host != holder)], heldBefore),
                "every kind the fenced host held runs on a peer before the host is let back in");
            await rejoinBar.DisposeAsync();
            await ReplicaPhases.WaitForPhaseAsync(holder, ReplicaPhase.Serving, ReadmissionBound);
            await Task.Delay(3 * cluster.PlacementInterval);

            old.Context.Invoking(context => context.EnsureOwner()).Should().Throw<OwnershipLostException>("an old tenure stays ended after readmission");
            await AssertBeginRefusedAsync(holder, old, "a fenced transaction on an old tenure is refused after readmission too");
            factory.Journal.Tenures.Count(tenure => tenure.Token == old.Token).Should().Be(1, "the old tenure never starts again");
            factory.Journal.Tenures.Where(tenure => tenure.ReplicaId == old.ReplicaId && tenure.AcquiredAt > old.AcquiredAt)
                .Should().NotContain(tenure => tenure.Token <= next.Token, "the readmitted host acts on the probe only through a new tenure");
            next.StoppingAt.Should().BeNull("the peer that took the unit over keeps it");
            (await UnitKinds.OwnedByAsync(holder)).Intersect(heldBefore).Should().BeEmpty(
                "the readmitted host's old units do not resume: each runs where it was taken over");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (chain is not null)
            {
                await chain.DisposeAsync();
            }

            await factory.RestoreFleetAsync(failure);
        }
    }

    private static async Task QuietlyAsync(Func<Task> dispose)
    {
        try
        {
            await dispose();
        }
        catch (Exception)
        {
        }
    }

    private static string ReplicaIdOf(IServiceProvider host) => host.GetRequiredService<IOptions<ClusterOptions>>().Value.ReplicaId!;

    private static async Task AssertBeginRefusedAsync(IServiceProvider holder, ProbeTenure tenure, string because)
    {
        await using var scope = holder.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await tenure.Context.Invoking(context => context.BeginFencedTransactionAsync(db)).Should().ThrowAsync<OwnershipLostException>(because);
    }

    private static Task InsertAsync(ReeveDbContext db, Guid marker, long token) =>
        db.Database.ExecuteSqlAsync($"INSERT INTO acceptance.fenced_write (marker, token) VALUES ({marker}, {token})");

    private async Task CreateWriteTableAsync()
    {
        await using var connection = new NpgsqlConnection(factory.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "CREATE SCHEMA IF NOT EXISTS acceptance; CREATE TABLE IF NOT EXISTS acceptance.fenced_write (marker uuid PRIMARY KEY, token bigint NOT NULL);",
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private Task<bool> MarkerExistsAsync(Guid marker) =>
        AcceptanceSupport.ScalarAsync<bool>(factory, "SELECT EXISTS (SELECT 1 FROM acceptance.fenced_write WHERE marker = @marker)", ("marker", marker));

    private async Task<long> RowsOfAsync(long token) =>
        await AcceptanceSupport.ScalarAsync<long>(factory, "SELECT count(*) FROM acceptance.fenced_write WHERE token = @token", ("token", token));

    private async Task<long> OpenTransactionsAsync(int pid) =>
        await AcceptanceSupport.ScalarAsync<long>(
            factory, "SELECT count(*) FROM pg_stat_activity WHERE pid = @pid AND xact_start IS NOT NULL", ("pid", pid));

    private sealed class StaleChain(IServiceProvider holder, ProbeTenure tenure, Func<int, Task<long>> openTransactions) : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private (AsyncServiceScope Scope, FencedDbContextTransaction Transaction)? last;
        private Task loop = Task.CompletedTask;
        private readonly TaskCompletionSource firstOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FirstOpened => firstOpened.Task;

        public long BegunAt { get; private set; }

        public int BackendPid { get; private set; }

        public FencedDbContextTransaction? Open => last?.Transaction;

        public long OpenAtRefusal { get; private set; }

        public Task RunUntilRefusedAsync(TimeSpan every) => loop = RunAsync(every, stop.Token);

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await QuietlyAsync(() => loop);
            if (last is { } open)
            {
                await QuietlyAsync(() => EndAsync(open));
            }

            stop.Dispose();
        }

        private async Task RunAsync(TimeSpan every, CancellationToken cancellation)
        {
            while (!cancellation.IsCancellationRequested)
            {
                var scope = holder.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                var begunAt = Stopwatch.GetTimestamp();
                FencedDbContextTransaction transaction;
                try
                {
                    transaction = await tenure.Context.BeginFencedTransactionAsync(db, cancellationToken: cancellation);
                }
                catch (OwnershipLostException)
                {
                    await scope.DisposeAsync();
                    OpenAtRefusal = last is null ? 0 : await openTransactions(BackendPid);
                    return;
                }
                catch
                {
                    await scope.DisposeAsync();
                    throw;
                }

                await InsertAsync(db, Guid.NewGuid(), tenure.Token);
                var pid = await db.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync(cancellation);
                var previous = last;
                (last, BegunAt, BackendPid) = ((scope, transaction), begunAt, pid);
                firstOpened.TrySetResult();

                if (previous is { } ended)
                {
                    await EndAsync(ended);
                }

                await Task.Delay(every, cancellation);
            }
        }

        private static async Task EndAsync((AsyncServiceScope Scope, FencedDbContextTransaction Transaction) open)
        {
            try
            {
                await open.Transaction.DisposeAsync();
            }
            finally
            {
                await open.Scope.DisposeAsync();
            }
        }
    }
}
