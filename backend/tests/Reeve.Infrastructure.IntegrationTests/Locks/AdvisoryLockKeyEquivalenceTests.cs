using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Workloads;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Locks;

[Collection("InfrastructureIntegration")]
public sealed class AdvisoryLockKeyEquivalenceTests
{
    public static TheoryData<string> RawKeyNames => ["data-protection", "workflow-seed", "helper-graph", "gateway-settings"];

    private static long RawKey(string name) => name switch
    {
        "data-protection" => DataProtectionKeyAdvisoryLock.Key,
        "workflow-seed" => WorkflowSeedAdvisoryLock.Key,
        "helper-graph" => HelperGraphAdvisoryLock.Key,
        _ => WorkloadGatewaySettingsAdvisoryLock.Key,
    };

    [Theory]
    [MemberData(nameof(RawKeyNames))]
    public async Task A_name_hashed_on_the_client_keeps_the_lock_of_the_old_bigint_statement(string name)
    {
        var dbName = $"key-raw-{name}-{Guid.NewGuid():N}";
        await using var packageDb = await TestDbContextFactory.CreateAsync(dbName);
        await using var oldDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false, ensureCreated: false);
        var key = RawKey(name);
        await using var packageTx = await packageDb.Database.BeginTransactionAsync();
        await packageDb.Database.AdvisoryXactLockAsync(AdvisoryLockKey.FromRaw(key));
        await using var oldTx = await oldDb.Database.BeginTransactionAsync();

        var oldStatementGetsIt = await oldDb.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({key}) AS \"Value\"").SingleAsync();

        oldStatementGetsIt.Should().BeFalse();
        await oldTx.RollbackAsync();
        await packageTx.RollbackAsync();
        await using var holdOld = await oldDb.Database.BeginTransactionAsync();
        await oldDb.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})");
        await using var tryPackage = await packageDb.Database.BeginTransactionAsync();
        (await packageDb.Database.TryAdvisoryXactLockAsync(AdvisoryLockKey.FromRaw(key))).Should().BeFalse();
    }

    [Fact]
    public async Task A_name_hashed_by_the_server_keeps_the_lock_of_the_old_hashtextextended_statement()
    {
        var dbName = $"key-hashed-{Guid.NewGuid():N}";
        await using var packageDb = await TestDbContextFactory.CreateAsync(dbName);
        await using var oldDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false, ensureCreated: false);
        var device = Guid.NewGuid();
        var workflow = Guid.NewGuid();
        var instance = Guid.NewGuid();
        var source = Guid.NewGuid();
        var helper = Guid.NewGuid();
        var fingerprint = $"alert-{Guid.NewGuid():N}";
        await using var packageTx = await packageDb.Database.BeginTransactionAsync();
        await DeviceModelAdvisoryLocks.AcquireAsync(packageDb, [device], CancellationToken.None);
        await DeviceModelAdvisoryLocks.AcquireWorkflowAsync(packageDb, [workflow], CancellationToken.None);
        await packageDb.Database.AdvisoryXactLockAsync(WorkloadTokenService.RotateLockKey(instance));
        await packageDb.Database.AdvisoryXactLockAsync(DeviceModelGate.SourceKey(source));
        await packageDb.Database.AdvisoryXactLockAsync(DeviceModelGate.DeviceKey(device));
        await packageDb.Database.AdvisoryXactLockAsync(AdvisoryLockKey.FromHashedText(helper.ToString("N")));
        await packageDb.Database.AdvisoryXactLockAsync(AdvisoryLockKey.FromHashedText(fingerprint));
        await using var oldTx = await oldDb.Database.BeginTransactionAsync();
        var names = new[]
        {
            $"device-model-revalidation:{device:D}",
            $"device-model-workflow:{workflow:D}",
            $"workload-token-rotate:{instance:N}",
            $"device-model-gate:{source:D}",
            $"device-model-gate-device:{device:D}",
            helper.ToString("N"),
            fingerprint,
        };

        foreach (var name in names)
        {
            var oldStatementGetsIt = await oldDb.Database.SqlQuery<bool>(
                $"SELECT pg_try_advisory_xact_lock(hashtextextended({name}, 0)) AS \"Value\"").SingleAsync();
            oldStatementGetsIt.Should().BeFalse(name);
        }

        await oldTx.RollbackAsync();
        await packageTx.RollbackAsync();
        await using var holdOld = await oldDb.Database.BeginTransactionAsync();
        foreach (var name in names)
        {
            await oldDb.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({name}, 0))");
        }

        await using var tryPackage = await packageDb.Database.BeginTransactionAsync();
        foreach (var name in names)
        {
            (await packageDb.Database.TryAdvisoryXactLockAsync(AdvisoryLockKey.FromHashedText(name))).Should().BeFalse(name);
        }
    }

    [Fact]
    public async Task A_boot_lock_keeps_the_lock_of_the_old_session_statement()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:PrimaryDatabase"] =
                $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database=reeve;" +
                "Username=reeve;Password=reeve;Pooling=false",
        }).Build();
        await using var oldSession = new NpgsqlConnection(configuration.GetConnectionString("PrimaryDatabase"));
        await oldSession.OpenAsync();

        // Repeated because the server frees a lock left to the session's end only after the client's close returns:
        // a release that leaned on the close passed most single rounds and failed a few percent of them.
        for (var round = 0; round < 100; round++)
        {
            var name = $"key-boot-{Guid.NewGuid():N}";
            await using (var held = await new SessionLocks(configuration).TryAcquireAsync(name))
            {
                held.Should().NotBeNull();
                (await TryOldStatementAsync(oldSession, name)).Should().BeFalse();
            }

            (await TryOldStatementAsync(oldSession, name)).Should().BeTrue("disposing the boot lock released the key");
            (await new SessionLocks(configuration).TryAcquireAsync(name)).Should().BeNull("the old statement's session holds the key now");
            await UnlockOldStatementAsync(oldSession, name);
        }
    }

    private static async Task UnlockOldStatementAsync(NpgsqlConnection connection, string name)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_advisory_unlock(@key)";
        command.Parameters.AddWithValue("key", SessionLocks.KeyOf(name));
        await command.ExecuteScalarAsync();
    }

    private static async Task<bool> TryOldStatementAsync(NpgsqlConnection connection, string name)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_try_advisory_lock(@key)";
        command.Parameters.AddWithValue("key", SessionLocks.KeyOf(name));
        return await command.ExecuteScalarAsync() is true;
    }
}
