using System.Diagnostics;
using System.Text;
using AwesomeAssertions;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed class DatabaseUnreachableBootTests
{
    private readonly ITestOutputHelper output;

    public DatabaseUnreachableBootTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task A_database_unreachable_past_the_wait_fails_the_boot_without_counting_it()
    {
        var apiAssemblyPath = typeof(Program).Assembly.Location;
        var contentRoot = Directory.CreateTempSubdirectory("reeve-database-unreachable-").FullName;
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
            psi.Environment["REPLICA_ID"] = $"it-{Guid.NewGuid():N}";
            psi.Environment["ASPNETCORE_CONTENTROOT"] = contentRoot;
            psi.Environment["DOTNET_CONTENTROOT"] = contentRoot;
            psi.Environment["ConnectionStrings__PrimaryDatabase"] =
                "Host=127.0.0.1;Port=1;Database=unreachable_boot_dummy;Username=postgres;Password=UnreachableBootTestPassword";
            psi.Environment["ConnectionStrings__Orleans"] =
                "Host=127.0.0.1;Port=1;Database=unreachable_boot_dummy_orleans;Username=postgres;Password=UnreachableBootTestPassword";
            psi.Environment["Redis__ConnectionString"] = "127.0.0.1:6379";
            psi.Environment["Cluster__Redis__AskAuthenticationKey"] = "UnreachableBootAskAuthenticationKeyAtLeast32BytesLong0123";
            psi.Environment["BootstrapAdmin__InitialPassword"] = "UnreachableBootAdminPassword123!";
            psi.Environment["Authentication__Jwt__SigningKey"] =
                "UnreachableBootJwtSigningKeyMustBeAtLeast32CharsLong0123456789";
            psi.Environment["Authentication__Oidc__StateSigningKey"] =
                "UnreachableBootOidcStateSigningKeyMustBeAtLeast32CharsLong0123456789";
            psi.Environment["Database__StartupWaitSeconds"] = "5";
            psi.Environment["Database__Startup__RunMigrationsOnStartup"] = "true";

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
            var stopwatch = Stopwatch.StartNew();
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var killCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(killCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"The host did not exit within 60s.\n{stderr}");
            }
            stopwatch.Stop();
            output.WriteLine($"exit {process.ExitCode} after {stopwatch.Elapsed}\n[stdout]\n{stdout}\n[stderr]\n{stderr}");

            process.ExitCode.Should().Be(75);
            stopwatch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(5), "the boot waits out the window first");
            var log = stderr.ToString();
            log.Should().Contain("Retrying");
            log.Should().Contain("not counted toward safe mode");
            log.Should().Contain("127.0.0.1:1");
            log.Should().NotContain("UnreachableBootTestPassword");
        }
        finally
        {
            try { Directory.Delete(contentRoot, recursive: true); } catch { }
        }
    }
}
