using System.Diagnostics;
using System.Net.Sockets;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

public sealed class MinioContainerFixture : IAsyncLifetime
{
    private const string MinioImage = "pgsty/minio:RELEASE.2026-08-04T00-00-00Z";
    public const string AccessKey = "reeve";
    public const string SecretKey = "reeve-secret";
    public const string DefaultBucket = "reeve-tests";

    private static string? CiMinioEndpoint => Environment.GetEnvironmentVariable("CI_MINIO_ENDPOINT");
    private static bool UseCiServices => !string.IsNullOrWhiteSpace(CiMinioEndpoint);

    private readonly string _containerName = $"reeve-minio-it-{Guid.NewGuid():N}";
    private int _port;

    public string Endpoint { get; private set; } = string.Empty;

    public bool Started { get; private set; }

    public async ValueTask InitializeAsync()
    {
        if (!DockerAvailable())
        {
            return;
        }

        if (UseCiServices)
        {
            Endpoint = CiMinioEndpoint!;
            await WaitForReadyAsync().ConfigureAwait(false);
            Started = true;
            return;
        }

        _port = GetFreeTcpPort();
        await RunDockerCommandAsync(
            "run",
            "-d",
            "--rm",
            "--name", _containerName,
            "-e", $"MINIO_ROOT_USER={AccessKey}",
            "-e", $"MINIO_ROOT_PASSWORD={SecretKey}",
            "-p", $"{_port}:9000",
            MinioImage,
            "server", "/data").ConfigureAwait(false);
        Endpoint = $"http://127.0.0.1:{_port}";
        await WaitForReadyAsync().ConfigureAwait(false);
        Started = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Started && !UseCiServices)
        {
            await RunProcessAsync("docker", ["rm", "-f", "-v", _containerName]).ConfigureAwait(false);
        }
    }

    public static bool DockerAvailable()
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo("docker", "version")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            process.Start();
            if (!process.WaitForExit(2000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public void SkipIfUnavailable()
    {
        Assert.SkipUnless(Started,
            "MinIO container is not available — Docker not installed or container failed to start. "
            + "S3 integration tests require Docker locally; CI provides MinIO via CI_MINIO_ENDPOINT.");
    }

    private async Task WaitForReadyAsync()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var resp = await client.GetAsync(new Uri(Endpoint + "/minio/health/ready")).ConfigureAwait(false);
                if ((int)resp.StatusCode < 500)
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
            await Task.Delay(500).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"MinIO at {Endpoint} did not become ready within 60s. Last error: {lastError?.Message}");
    }

    private static async Task RunDockerCommandAsync(params string[] arguments)
    {
        var result = await RunProcessAsync("docker", arguments).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Docker command failed: docker {string.Join(' ', arguments)}{Environment.NewLine}{result.StdErr}");
        }
    }

    private static async Task<ProcessResult> RunProcessAsync(string fileName, string[] arguments)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);
}
