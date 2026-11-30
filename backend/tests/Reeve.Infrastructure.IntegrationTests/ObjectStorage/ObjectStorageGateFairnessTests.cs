using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class ObjectStorageGateFairnessTests
{
    [Fact]
    public async Task Probe_remains_healthy_when_a_switch_starts_after_its_initial_state_read()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Probe_remains_healthy_when_a_switch_starts_after_its_initial_state_read));
        var store = Substitute.For<IObjectStorage>();
        var provider = Substitute.For<IObjectStorageProvider>();
        provider.ForCore(Arg.Any<string>()).Returns(store);
        store.PutBytesAsync(Arg.Any<string>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<PutOptions?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                db.ObjectStorageMigrations.Add(ObjectStorageReplica.NewMigration(ObjectStorageMigrationStatus.Pending));
                await db.SaveChangesAsync();
                throw new ObjectStorageMigrationInProgressException();
            });

        var result = await ObjectStorageAdministrationService.ProbeAsync(provider, db, CancellationToken.None);

        result.Ok.Should().BeTrue("the write was refused because a switch became active during this poll");
    }

    [Fact]
    public async Task Probe_reports_an_admission_timeout_as_unhealthy_during_a_migration()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Probe_reports_an_admission_timeout_as_unhealthy_during_a_migration));
        db.ObjectStorageMigrations.Add(ObjectStorageReplica.NewMigration(ObjectStorageMigrationStatus.Pending));
        await db.SaveChangesAsync();
        var store = Substitute.For<IObjectStorage>();
        var provider = Substitute.For<IObjectStorageProvider>();
        provider.ForCore(Arg.Any<string>()).Returns(store);
        store.PutBytesAsync(Arg.Any<string>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<PutOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new ObjectStorageMigrationInProgressException(
                "Object storage is switching backends and could not start this operation; retry shortly."));

        var result = await ObjectStorageAdministrationService.ProbeAsync(provider, db, CancellationToken.None);

        result.Ok.Should().BeFalse("a refused probe caused by a stuck admission drain is an actual health failure");
    }


    [Fact]
    public async Task Probe_checks_the_source_backend_after_a_genuine_migration_write_refusal()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Probe_checks_the_source_backend_after_a_genuine_migration_write_refusal));
        db.ObjectStorageMigrations.Add(ObjectStorageReplica.NewMigration(ObjectStorageMigrationStatus.Pending));
        await db.SaveChangesAsync();
        var store = Substitute.For<IObjectStorage>();
        var provider = Substitute.For<IObjectStorageProvider>();
        provider.ForCore(Arg.Any<string>()).Returns(store);
        store.PutBytesAsync(Arg.Any<string>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<PutOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new ObjectStorageMigrationInProgressException());
        store.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<ObjectMetadata?>(new IOException("source backend unavailable")));

        var result = await ObjectStorageAdministrationService.ProbeAsync(provider, db, CancellationToken.None);

        result.Ok.Should().BeFalse("a migration refusal must not hide a source backend failure");
        result.Error.Should().Contain("source backend unavailable");
    }

    [PerformanceFact]
    public async Task Claim_drain_acquires_while_reads_and_writes_keep_arriving()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Claim_drain_acquires_while_reads_and_writes_keep_arriving));
        await using var replica = ObjectStorageReplica.Build(db, Path.GetTempPath());
        using var stop = new CancellationTokenSource();
        var workers = Enumerable.Range(0, 8).Select(index => HoldAndRenewSharedGateAsync(db, index, writes: index % 2 == 0, stop.Token)).ToArray();
        await Task.Delay(TimeSpan.FromMilliseconds(250));

        var drain = await BeginDrainAsync(db);
        try
        {
            var acquired = await ObjectStorageAuthority.TryDrainAsync(drain, TimeSpan.FromSeconds(5),
                withMigrationMutex: true, CancellationToken.None);
            acquired.Should().BeTrue("the claim blocks later writes while reads remain outside its drain");
        }
        finally
        {
            await drain.DisposeAsync();
            stop.Cancel();
            await Task.WhenAll(workers);
        }
    }

    [PerformanceFact]
    public async Task Cutover_drain_acquires_while_reads_keep_arriving()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Cutover_drain_acquires_while_reads_keep_arriving));
        await using var replica = ObjectStorageReplica.Build(db, Path.GetTempPath());
        using var stop = new CancellationTokenSource();
        var workers = Enumerable.Range(0, 8).Select(index => HoldAndRenewSharedGateAsync(db, index, writes: false, stop.Token)).ToArray();
        await Task.Delay(TimeSpan.FromMilliseconds(250));

        var drain = await BeginDrainAsync(db);
        try
        {
            var acquired = await ObjectStorageAuthority.TryDrainAsync(drain, TimeSpan.FromSeconds(5),
                withMigrationMutex: false, CancellationToken.None);
            acquired.Should().BeTrue("cutover admission prevents new reads from overtaking its drain");
        }
        finally
        {
            await drain.DisposeAsync();
            stop.Cancel();
            await Task.WhenAll(workers);
        }
    }

    [Fact]
    public async Task A_cancelled_gate_statement_marks_only_the_owned_gate_connection_suspect()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_cancelled_gate_statement_marks_only_the_owned_gate_connection_suspect));
        var ownedOptions = new DbContextOptionsBuilder<ObjectStorageGateDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()).Options;
        await using var owned = new ObjectStorageGateDbContext(ownedOptions);
        await owned.Database.OpenConnectionAsync();
        using var ownedCancellation = new CancellationTokenSource();
        ownedCancellation.Cancel();
        Func<Task> ownedCall = () => ObjectStorageAuthority.ReadUnderSharedGateAsync(
            owned, mutating: false, TimeSpan.FromSeconds(1), ownedCancellation.Token);
        var ownedFailure = await ownedCall.Should().ThrowAsync<OperationCanceledException>();
        ObjectStorageAuthority.IsAdmissionCommandFailure(ownedFailure.Which).Should().BeTrue();

        await db.Database.OpenConnectionAsync();
        using var joinedCancellation = new CancellationTokenSource();
        joinedCancellation.Cancel();
        Func<Task> joinedCall = () => ObjectStorageAuthority.ReadUnderSharedGateAsync(
            db, mutating: false, TimeSpan.FromSeconds(1), joinedCancellation.Token);
        var joinedFailure = await joinedCall.Should().ThrowAsync<OperationCanceledException>();
        ObjectStorageAuthority.IsAdmissionCommandFailure(joinedFailure.Which).Should().BeFalse(
            "the gate cannot release or clear a session owned by the application's DbContext");
    }

    [Fact]
    public async Task A_joined_lease_can_reenter_while_cutover_holds_admission()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_joined_lease_can_reenter_while_cutover_holds_admission));
        await using var readTx = await db.Database.BeginTransactionAsync();
        await ObjectStorageAuthority.ReadUnderSharedGateAsync(db, mutating: false,
            TimeSpan.FromSeconds(2), CancellationToken.None);

        await using var drain = await BeginDrainAsync(db);
        var drainTask = ObjectStorageAuthority.TryDrainAsync(drain, TimeSpan.FromSeconds(15),
            withMigrationMutex: false, CancellationToken.None, TimeSpan.FromSeconds(5));
        await WaitForAdmissionExclusiveAsync(db, TimeSpan.FromSeconds(5));

        await using (var outsider = new ReeveDbContext(
                         new DbContextOptionsBuilder<ReeveDbContext>()
                             .UseNpgsql(db.Database.GetConnectionString()).Options))
        await using (var outsiderTx = await outsider.Database.BeginTransactionAsync())
        {
            var refused = () => ObjectStorageAuthority.ReadUnderSharedGateAsync(
                outsider, mutating: false, TimeSpan.Zero, CancellationToken.None);
            await refused.Should().ThrowAsync<ObjectStorageMigrationInProgressException>();
        }

        await ObjectStorageAuthority.ReadUnderSharedGateAsync(db, mutating: false,
            TimeSpan.FromSeconds(2), CancellationToken.None);
        await readTx.CommitAsync();

        (await drainTask).Should().BeTrue("the drain completes after the re-entrant transaction releases its lease");
    }

    [Fact]
    public async Task A_write_is_refused_while_claim_holds_write_admission_and_waits_for_a_lease()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_write_is_refused_while_claim_holds_write_admission_and_waits_for_a_lease));
        await using var replica = ObjectStorageReplica.Build(db, Path.GetTempPath());
        await using var existingWrite = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()).Options);
        await using var existingTx = await existingWrite.Database.BeginTransactionAsync();
        await existingWrite.Database.ExecuteSqlRawAsync(
            $"SELECT pg_advisory_xact_lock_shared(hashtextextended('{ObjectStorageAuthority.WriteLockName}', 0))");

        await using var drain = await BeginDrainAsync(db);
        var attempt = ObjectStorageAuthority.TryDrainAsync(drain, TimeSpan.FromSeconds(5),
            withMigrationMutex: true, CancellationToken.None, TimeSpan.FromSeconds(2));
        await WaitForWriteAdmissionExclusiveAsync(db, TimeSpan.FromSeconds(5));

        await using var caller = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()).Options);
        await using var callerTx = await caller.Database.BeginTransactionAsync();
        var act = () => ObjectStorageAuthority.ReadUnderSharedGateAsync(caller, mutating: true,
            TimeSpan.FromMilliseconds(200), CancellationToken.None);
        var refused = await act.Should().ThrowAsync<ObjectStorageMigrationInProgressException>();
        refused.Which.Message.Should().Contain("could not start this operation");

        await existingTx.CommitAsync();
        (await attempt).Should().BeTrue();
    }

    [Fact]
    public async Task Nested_own_connection_storage_call_reenters_while_cutover_holds_admission()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Nested_own_connection_storage_call_reenters_while_cutover_holds_admission));
        await using var replica = ObjectStorageReplica.Build(db, Path.GetTempPath());
        await replica.PutAsync("nested-source", [1, 2, 3]);
        using var scope = replica.Services.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore(ObjectStorageReplica.Subsystem);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new CallbackReadStream([4, 5, 6], async () =>
        {
            entered.TrySetResult();
            await continueRead.Task;
            (await storage.GetBytesAsync("nested-source")).Should().Equal([1, 2, 3]);
        });
        var outer = storage.PutStreamAsync("nested-outer", source, sizeHint: 3);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using var drain = await BeginDrainAsync(db);
        var drainTask = ObjectStorageAuthority.TryDrainAsync(drain, TimeSpan.FromSeconds(5),
            withMigrationMutex: false, CancellationToken.None, TimeSpan.FromSeconds(2));
        await WaitForAdmissionExclusiveAsync(db, TimeSpan.FromSeconds(5));
        continueRead.TrySetResult();
        await outer.WaitAsync(TimeSpan.FromSeconds(5));
        (await drainTask).Should().BeTrue("the nested read completed without re-taking admission");
    }

    private static async Task HoldAndRenewSharedGateAsync(ReeveDbContext root, int index, bool writes, CancellationToken ct)
    {
        var connectionString = root.Database.GetConnectionString();
        var options = new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(index * 15), ct);
            while (!ct.IsCancellationRequested)
            {
                await using var db = new ReeveDbContext(options);
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await ObjectStorageAuthority.ReadUnderSharedGateAsync(db, writes, TimeSpan.FromSeconds(5), ct);
                await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static async Task<ReeveDbContext> BeginDrainAsync(ReeveDbContext root)
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(root.Database.GetConnectionString()).Options;
        var drain = new ReeveDbContext(options);
        await drain.Database.BeginTransactionAsync();
        return drain;
    }

    private static async Task WaitForWriteAdmissionExclusiveAsync(ReeveDbContext root, TimeSpan timeout)
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(root.Database.GetConnectionString()).Options;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            await using var probe = new ReeveDbContext(options);
            await probe.Database.OpenConnectionAsync();
            await using var command = probe.Database.GetDbConnection().CreateCommand();
            command.CommandText =
                $"SELECT CASE WHEN pg_try_advisory_lock_shared(hashtextextended('{ObjectStorageAuthority.WriteAdmissionLockName}', 0)) " +
                $"THEN pg_advisory_unlock_shared(hashtextextended('{ObjectStorageAuthority.WriteAdmissionLockName}', 0)) ELSE false END";
            if (await command.ExecuteScalarAsync() is false)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }

        throw new TimeoutException("The claim did not take write admission before the test deadline.");
    }

    private static async Task WaitForAdmissionExclusiveAsync(ReeveDbContext root, TimeSpan timeout)
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(root.Database.GetConnectionString()).Options;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            await using var probe = new ReeveDbContext(options);
            await probe.Database.OpenConnectionAsync();
            await using var command = probe.Database.GetDbConnection().CreateCommand();
            command.CommandText =
                $"SELECT CASE WHEN pg_try_advisory_lock_shared(hashtextextended('{ObjectStorageAuthority.AdmissionLockName}', 0)) " +
                $"THEN pg_advisory_unlock_shared(hashtextextended('{ObjectStorageAuthority.AdmissionLockName}', 0)) ELSE false END";
            if (await command.ExecuteScalarAsync() is false)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }

        throw new TimeoutException("The cutover did not take general admission before the test deadline.");
    }

    private sealed class CallbackReadStream(byte[] data, Func<Task> beforeRead) : MemoryStream(data, writable: false)
    {
        private int _invoked;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _invoked, 1) == 0)
            {
                await beforeRead();
            }

            return await base.ReadAsync(buffer, cancellationToken);
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _invoked, 1) == 0)
            {
                await beforeRead();
            }

            return await base.ReadAsync(buffer, offset, count, cancellationToken);
        }
    }

}
