using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;
using Xunit;

namespace Reeve.Api.IntegrationTests;

public sealed class MigrateOnlyWithoutServingSecretsTests : IAsyncLifetime
{
    private readonly MultiReplicaTotpTestFixture fixture = new();

    public async ValueTask InitializeAsync() => await fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await fixture.DisposeAsync();

    [Fact]
    public async Task Migrate_only_in_production_runs_without_the_jwt_and_oidc_state_keys()
    {
        var run = await RunAsync(migrateOnly: true);

        run.ExitCode.Should().Be(0, run.Output);
    }

    [Fact]
    public async Task A_serving_host_in_production_refuses_to_start_without_the_jwt_key()
    {
        var run = await RunAsync(migrateOnly: false);

        run.ExitCode.Should().NotBe(0, run.Output);
        run.Output.Should().Contain("Authentication:Jwt:SigningKey must be configured");
    }

    private async Task<(int ExitCode, string Output)> RunAsync(bool migrateOnly)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(typeof(Program).Assembly.Location);
        if (migrateOnly)
        {
            psi.ArgumentList.Add("--migrate-only");
        }

        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["REPLICA_ID"] = $"it-{Guid.NewGuid():N}";
        psi.Environment["ASPNETCORE_CONTENTROOT"] = AppContext.BaseDirectory;
        psi.Environment["DOTNET_CONTENTROOT"] = AppContext.BaseDirectory;
        psi.Environment["ConnectionStrings__PrimaryDatabase"] = fixture.PostgresConnectionString;
        psi.Environment["ConnectionStrings__Orleans"] = OrleansTestDatabase.ConnectionStringFor(fixture.PostgresConnectionString);
        psi.Environment["BootstrapAdmin__InitialPassword"] = "MigrateOnlyJobPassword123!";
        psi.Environment.Remove("Authentication__Jwt__SigningKey");
        psi.Environment.Remove("Authentication__Oidc__StateSigningKey");
        psi.Environment["Redis__ConnectionString"] = "127.0.0.1:1";
        psi.Environment["Bootstrap__WatchdogEnabled"] = "false";

        var output = new StringBuilder();
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (output) { output.AppendLine(e.Data); } } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (output) { output.AppendLine(e.Data); } } };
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
            throw new TimeoutException($"The host did not exit.\n{output}");
        }

        return (process.ExitCode, output.ToString());
    }
}
