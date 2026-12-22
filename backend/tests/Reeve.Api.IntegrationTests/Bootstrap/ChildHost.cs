using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;

namespace Reeve.Api.IntegrationTests.Bootstrap;

internal interface IClusterTestServices
{
    string PostgresConnectionString { get; }

    string RedisConnectionString { get; }
}

internal static class ChildHostEnvironment
{
    public static Dictionary<string, string> Serving(
        IClusterTestServices services, string? replicaId, string leaseTtl, out int port)
    {
        port = FreePort();
        var environment = new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__PrimaryDatabase"] = services.PostgresConnectionString,
            ["BootstrapAdmin__InitialPassword"] = "ClusterStartupPassword123!",
            ["BootstrapAdmin__UserName"] = "admin",
            ["BootstrapAdmin__DisplayName"] = "Administrator",
            ["BootstrapAdmin__Email"] = "admin@reeve.local",
            ["OpenTelemetry__MetricsEndpoint"] = string.Empty,
            ["OpenTelemetry__TracesEndpoint"] = string.Empty,
        };
        if (replicaId is not null)
        {
            environment["REPLICA_ID"] = replicaId;
        }

        environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        environment["BackendCluster__AdvertisedAddress"] = "127.0.0.1";
        environment["BackendCluster__SiloPort"] = SiloPorts.NextSetting();
        environment["Cluster__LeaseTtl"] = leaseTtl;
        environment["Cluster__ProxyReadTimeout"] = "00:10:00";
        environment["Redis__ConnectionString"] = services.RedisConnectionString;
        environment["Cluster__Redis__AskAuthenticationKey"] = "ClusterStartupAskAuthenticationKeyAtLeast32BytesLong0123";
        environment["Authentication__Jwt__SigningKey"] = "ClusterStartupJwtSigningKeyMustBeAtLeast32CharsLong0123";
        environment["Authentication__Oidc__StateSigningKey"] = "ClusterStartupOidcStateSigningKeyMustBeAtLeast32CharsLong";
        return environment;
    }

    public static async Task MigrateAsync(IClusterTestServices services, TimeSpan timeout)
    {
        using (var host = ChildHost.Start(Serving(services, $"migrates-{Guid.NewGuid():N}", "00:00:30", out var port), []))
        {
            if (!await host.WaitUntilReadyAsync(port, timeout))
            {
                throw new TimeoutException($"The host that migrates the database did not become ready.\n{host.Log}");
            }
        }

        await using var connection = new NpgsqlConnection(services.PostgresConnectionString);
        await connection.OpenAsync();
        await using var gone = new NpgsqlCommand(
            "UPDATE reeve_cluster.member SET lease_expires_at = clock_timestamp() - interval '1 day'", connection);
        await gone.ExecuteNonQueryAsync();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

internal sealed class ChildHost : IDisposable
{
    private readonly Process process;
    private readonly StringBuilder log = new();
    private readonly List<string> errors = [];

    private ChildHost(Process process) => this.process = process;

    public bool HasExited => process.HasExited;

    public string Log
    {
        get
        {
            lock (log)
            {
                return log.ToString();
            }
        }
    }

    public IReadOnlyList<string> Errors
    {
        get
        {
            lock (log)
            {
                return [.. errors];
            }
        }
    }

    public static ChildHost Start(Dictionary<string, string> environment, string[] arguments, string? contentRoot = null)
    {
        contentRoot ??= ContentRootOfEveryChild();
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = contentRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        psi.Environment.Remove("REPLICA_ID");
        psi.Environment.Remove("Workflow__Engine__ReplicaId");
        psi.Environment["ASPNETCORE_CONTENTROOT"] = contentRoot;
        psi.Environment["DOTNET_CONTENTROOT"] = contentRoot;
        foreach (var (key, value) in environment)
        {
            psi.Environment[key] = value;
        }

        var child = new ChildHost(new Process { StartInfo = psi });
        child.process.OutputDataReceived += (_, e) => child.Append(e.Data);
        child.process.ErrorDataReceived += (_, e) => child.Append(e.Data, isError: true);
        child.process.Start();
        child.process.BeginOutputReadLine();
        child.process.BeginErrorReadLine();
        return child;
    }

    public async Task<int> WaitForExitAsync(TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            Kill();
            throw new TimeoutException($"The host did not exit.\n{Log}");
        }

        return process.ExitCode;
    }

    public async Task<bool> WaitUntilReadyAsync(int port, TimeSpan timeout)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !process.HasExited)
        {
            try
            {
                using var response = await client.GetAsync($"http://127.0.0.1:{port}/health/ready");
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return true;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        return false;
    }

    public void Kill()
    {
        try { process.Kill(entireProcessTree: true); } catch { }
    }

    public void Dispose()
    {
        Kill();
        process.Dispose();
    }

    private static string ContentRootOfEveryChild() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "reeve-cluster-start")).FullName;

    private void Append(string? line, bool isError = false)
    {
        if (line is null)
        {
            return;
        }

        lock (log)
        {
            log.AppendLine(line);
            if (isError)
            {
                errors.Add(line);
            }
        }
    }
}
