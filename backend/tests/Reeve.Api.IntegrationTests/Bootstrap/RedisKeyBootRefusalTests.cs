using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using Npgsql;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed class RedisKeyBootRefusalTests : IAsyncLifetime
{
    private const int BootFailureExitCode = 75;
    private static readonly TimeSpan ProcessExitTimeout = TimeSpan.FromSeconds(60);

    private readonly ITestOutputHelper output;
    private readonly MultiReplicaTotpTestFixture fixture = new();

    public RedisKeyBootRefusalTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();
        using var migration = ChildHost.Start(ChildHostEnvironment.MigrationJob(fixture, "redis-key-migrate"), ["--migrate-only"]);
        (await migration.WaitForExitAsync(TimeSpan.FromMinutes(3))).Should().Be(0, migration.Log);
    }

    public async ValueTask DisposeAsync() => await fixture.DisposeAsync();

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task A_serving_host_without_a_redis_key_fails_its_boot_and_names_the_key(string? connectionString)
    {
        var apiAssemblyPath = typeof(Program).Assembly.Location;
        var contentRoot = Directory.CreateTempSubdirectory("reeve-redis-key-").FullName;
        var replicaId = $"it-{Guid.NewGuid():N}";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = contentRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(apiAssemblyPath);
            psi.ArgumentList.Add("--safe-mode");

            psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
            psi.Environment["REPLICA_ID"] = replicaId;
            psi.Environment["ASPNETCORE_CONTENTROOT"] = contentRoot;
            psi.Environment["DOTNET_CONTENTROOT"] = contentRoot;
            psi.Environment.Remove("Redis__ConnectionString");
            if (connectionString is not null)
            {
                psi.Environment["Redis__ConnectionString"] = connectionString;
            }
            psi.Environment["ConnectionStrings__PrimaryDatabase"] = fixture.PostgresConnectionString;
            psi.Environment["ConnectionStrings__Orleans"] = OrleansTestDatabase.ConnectionStringFor(fixture.PostgresConnectionString);
            psi.Environment["Cluster__Redis__AskAuthenticationKey"] = "RedisKeyTestAskAuthenticationKeyAtLeast32BytesLong0123";
            psi.Environment["BootstrapAdmin__InitialPassword"] = "RedisKeyTestPassword123!";
            psi.Environment["Authentication__Jwt__SigningKey"] =
                "RedisKeyTestJwtSigningKeyMustBeAtLeast32CharsLong0123456789";
            psi.Environment["Authentication__Oidc__StateSigningKey"] =
                "RedisKeyTestOidcStateSigningKeyMustBeAtLeast32CharsLong0123456789";
            psi.Environment["Bootstrap__MaxStartupSeconds"] = "50";
            psi.Environment["Database__Startup__RunMigrationsOnStartup"] = "false";

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var killCts = new CancellationTokenSource(ProcessExitTimeout);
            try
            {
                await process.WaitForExitAsync(killCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"The host did not exit within {ProcessExitTimeout.TotalSeconds:F0}s.\n{stderr}");
            }
            output.WriteLine($"exit {process.ExitCode}\n[stdout]\n{stdout}\n[stderr]\n{stderr}");

            process.ExitCode.Should().Be(BootFailureExitCode,
                "an unhandled exception outside the counted start aborts the process without recording a failed boot");
            await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """SELECT "ConsecutiveFailures", "LastFailureReason" FROM bootstrap.replica_boot_state WHERE "ReplicaId" = @id""",
                connection);
            command.Parameters.AddWithValue("id", replicaId);
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue("the boot-failure path records the failed boot");
            reader.GetInt32(0).Should().Be(1);
            reader.GetString(1).Should().Contain("Redis:ConnectionString");
        }
        finally
        {
            try { Directory.Delete(contentRoot, recursive: true); } catch { }
        }
    }
}
