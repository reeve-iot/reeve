using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using Npgsql;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed class WatchdogTests : IAsyncLifetime
{
    private const int ExpectedWatchdogExitCode = 75;
    private static readonly TimeSpan ProcessExitTimeout = TimeSpan.FromSeconds(10);

    private readonly ITestOutputHelper output;
    private readonly MultiReplicaTotpTestFixture fixture = new();

    public WatchdogTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    public async ValueTask InitializeAsync() => await fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await fixture.DisposeAsync();

    [Fact]
    public async Task Watchdog_exits_75_and_increments_consecutive_failures_when_boot_hangs_past_max_startup_seconds()
    {
        var apiAssemblyPath = typeof(Program).Assembly.Location;
        apiAssemblyPath.Should().NotBeNullOrEmpty();
        File.Exists(apiAssemblyPath).Should().BeTrue(
            "Reeve.Api.dll must have been built into the test output directory by the project reference");

        await MigrateAsync(apiAssemblyPath);

        var contentRoot = Directory.CreateTempSubdirectory("reeve-watchdog-").FullName;
        try
        {
            var replicaId = $"watchdog-{Guid.NewGuid():N}";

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
            psi.ArgumentList.Add("--hang-startup");

            psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            psi.Environment["ASPNETCORE_CONTENTROOT"] = contentRoot;
            psi.Environment["DOTNET_CONTENTROOT"] = contentRoot;
            psi.Environment["ConnectionStrings__PrimaryDatabase"] = fixture.PostgresConnectionString;
            psi.Environment["ConnectionStrings__Orleans"] = OrleansTestDatabase.ConnectionStringFor(fixture.PostgresConnectionString);
            psi.Environment["Redis__ConnectionString"] = fixture.RedisConnectionString;
            psi.Environment["Cluster__Redis__AskAuthenticationKey"] = "WatchdogTestAskAuthenticationKeyAtLeast32BytesLong0123";
            psi.Environment["BootstrapAdmin__InitialPassword"] = "WatchdogTestPassword123!";
            psi.Environment["Authentication__Jwt__SigningKey"] =
                "WatchdogTestJwtSigningKeyMustBeAtLeast32CharsLong0123456789";
            psi.Environment["Authentication__Oidc__StateSigningKey"] =
                "WatchdogTestOidcStateSigningKeyMustBeAtLeast32CharsLong0123456789";
            psi.Environment["Bootstrap__MaxStartupSeconds"] = "2";
            psi.Environment["REPLICA_ID"] = replicaId;
            psi.Environment["Bootstrap__AutoEngageThreshold"] = "2";
            psi.Environment["Database__Startup__RunMigrationsOnStartup"] = "false";

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null) stdout.AppendLine(e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null) stderr.AppendLine(e.Data);
            };

            var stopwatch = Stopwatch.StartNew();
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
                output.WriteLine($"[stdout]\n{stdout}");
                output.WriteLine($"[stderr]\n{stderr}");
                throw new TimeoutException(
                    $"API child process did not exit within {ProcessExitTimeout.TotalSeconds:F0}s. " +
                    "Watchdog should have fired after Bootstrap:MaxStartupSeconds=2s.");
            }
            stopwatch.Stop();

            output.WriteLine($"Child process exited in {stopwatch.ElapsedMilliseconds} ms with code {process.ExitCode}.");
            output.WriteLine($"[stdout]\n{stdout}");
            output.WriteLine($"[stderr]\n{stderr}");

            process.ExitCode.Should().Be(ExpectedWatchdogExitCode,
                "the watchdog must exit the process with code 75 when ApplicationStarted is not reached within MaxStartupSeconds");

            stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30),
                "test must not exceed 30s wall-clock");

            await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """SELECT "ConsecutiveFailures", "LastFailureReason" FROM bootstrap.replica_boot_state WHERE "ReplicaId" = @id""", connection);
            command.Parameters.AddWithValue("id", replicaId);
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue($"watchdog must persist a boot-failure record for replica {replicaId}");
            reader.GetInt32(0).Should().Be(1,
                "ConsecutiveFailures must increment from 0 (fresh) to 1 after the first watchdog-triggered failure");
            reader.GetString(1).Should().Contain("Watchdog",
                "LastFailureReason should mention the watchdog trigger for diagnosability");
        }
        finally
        {
            try { Directory.Delete(contentRoot, recursive: true); } catch { }
        }
    }

    private async Task MigrateAsync(string apiAssemblyPath)
    {
        var contentRoot = Directory.CreateTempSubdirectory("reeve-watchdog-migrate-").FullName;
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
            psi.ArgumentList.Add("--migrate-only");
            psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
            psi.Environment["REPLICA_ID"] = $"it-{Guid.NewGuid():N}";
            psi.Environment["ASPNETCORE_CONTENTROOT"] = contentRoot;
            psi.Environment["DOTNET_CONTENTROOT"] = contentRoot;
            psi.Environment["ConnectionStrings__PrimaryDatabase"] = fixture.PostgresConnectionString;
            psi.Environment["ConnectionStrings__Orleans"] = OrleansTestDatabase.ConnectionStringFor(fixture.PostgresConnectionString);
            psi.Environment["BootstrapAdmin__InitialPassword"] = "WatchdogTestPassword123!";
            psi.Environment["Bootstrap__WatchdogEnabled"] = "false";

            var log = new StringBuilder();
            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (log) { log.AppendLine(e.Data); } } };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (log) { log.AppendLine(e.Data); } } };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var killCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try
            {
                await process.WaitForExitAsync(killCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"The migrate-only job did not exit.\n{log}");
            }

            process.ExitCode.Should().Be(0, log.ToString());
        }
        finally
        {
            try { Directory.Delete(contentRoot, recursive: true); } catch { }
        }
    }
}
