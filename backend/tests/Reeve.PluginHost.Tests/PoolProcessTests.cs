using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Python;
using Reeve.PluginHost.Tests.Files;
using Reeve.PluginHost.Tests.Python;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolProcessTests : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly int HealthPort = FreePort();

    private readonly FilesTestDirectory files = new();
    private readonly CancellationTokenSource stop = new();

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        stop.Dispose();
        files.Dispose();
    }

    [Fact]
    public async Task A_stop_signal_stops_the_silo_and_ends_the_process_with_exit_code_zero()
    {
        var silo = new ScriptedSilo();
        var (process, exits) = StartAsync(silo, HttpStatusCode.NotFound);
        var run = process.RunAsync(stop.Token);
        await silo.Read.WaitAsync(HangGuard);

        silo.StopBegan.IsCompleted.Should().BeFalse("the process still runs");
        await stop.CancelAsync();
        await silo.StopBegan.WaitAsync(HangGuard);

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
        exits.Should().BeEmpty();
    }

    [Fact]
    public async Task The_health_endpoint_answers_200_while_the_silo_runs_and_the_process_ends_after_the_silo_stops()
    {
        var silo = new ScriptedSilo();
        var (process, _) = StartAsync(silo, HttpStatusCode.NotFound);
        var run = process.RunAsync(stop.Token);
        await silo.Read.WaitAsync(HangGuard);
        using var http = new HttpClient();

        using var answer = await http.GetAsync(new Uri($"http://127.0.0.1:{HealthPort}{PoolHealthServer.Path}")).WaitAsync(HangGuard);

        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        await stop.CancelAsync();
        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
    }

    [Fact]
    public async Task A_401_during_the_stop_of_the_silo_makes_the_process_exit_with_the_revoked_token_code()
    {
        var silo = new ScriptedSilo { RefusedDuringStop = true };
        var (process, _) = StartAsync(silo, HttpStatusCode.Unauthorized);
        var run = process.RunAsync(stop.Token);
        await silo.Read.WaitAsync(HangGuard);

        await stop.CancelAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.TokenRevoked);
    }

    [Fact]
    public async Task A_stop_signal_while_python_is_installed_ends_the_process_with_exit_code_zero()
    {
        var archive = new PythonTestArchive { HeldArchive = new PythonTestArchive.Held() };
        await using var mirror = await PythonTestMirror.StartAsync(archive);
        var silo = new ScriptedSilo();
        var (process, exits) = StartAsync(silo, HttpStatusCode.NotFound, mirror: mirror.Address);
        var run = process.RunAsync(stop.Token);
        await archive.HeldArchive.WaitAsync();

        await stop.CancelAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
        exits.Should().BeEmpty();
        silo.Read.IsCompleted.Should().BeFalse("the pool never joined");
        PythonsOnDisk().Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_whose_python_takes_too_long_joins_without_it_and_gets_it_later()
    {
        var archive = new PythonTestArchive { HeldArchive = new PythonTestArchive.Held() };
        await using var mirror = await PythonTestMirror.StartAsync(archive);
        var silo = new ScriptedSilo();
        var clock = new ObservedTimeProvider();
        var logs = new RecordingLoggerFactory();
        var (process, _) = StartAsync(silo, HttpStatusCode.NotFound, clock, mirror.Address, logs);
        var run = process.RunAsync(stop.Token);
        await archive.HeldArchive.WaitAsync();
        await clock.WhenTimerCreated(PythonRuntime.JoinPatience).WaitAsync(HangGuard);
        (await HealthAsync()).Should().Be(HttpStatusCode.ServiceUnavailable);

        clock.Advance(PythonRuntime.JoinPatience);
        await silo.Read.WaitAsync(HangGuard);
        (await HealthAsync()).Should().Be(HttpStatusCode.OK);
        archive.HeldArchive.Released.SetResult();
        await logs.WaitForAsync(static entry => entry.Message.StartsWith("Python 3.14.11 is ready", StringComparison.Ordinal));

        await stop.CancelAsync();
        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
        PythonsOnDisk().Should().ContainSingle();
    }

    [Fact]
    public async Task A_pool_that_has_no_python_any_more_deletes_the_one_it_had()
    {
        Directory.CreateDirectory(files.Combine(PythonSettings.FolderName, "garage", "3.14.11-20261215", "bin"));
        var silo = new ScriptedSilo();
        var (process, _) = StartAsync(silo, HttpStatusCode.NotFound);
        var run = process.RunAsync(stop.Token);
        await silo.Read.WaitAsync(HangGuard);

        PythonsOnDisk().Should().BeEmpty();
        await stop.CancelAsync();
        await run.WaitAsync(HangGuard);
    }

    private static async Task<HttpStatusCode> HealthAsync()
    {
        using var http = new HttpClient();
        using var answer = await http.GetAsync(new Uri($"http://127.0.0.1:{HealthPort}{PoolHealthServer.Path}")).WaitAsync(HangGuard);
        return answer.StatusCode;
    }

    private string[] PythonsOnDisk() =>
        Directory.Exists(files.Combine(PythonSettings.FolderName, "garage"))
            ? Directory.GetFileSystemEntries(files.Combine(PythonSettings.FolderName, "garage"))
            : [];

    private (PoolProcess Process, List<int> Exits) StartAsync(ScriptedSilo silo, HttpStatusCode backendAnswer, TimeProvider? clock = null, string? mirror = null, ILoggerFactory? loggers = null)
    {
        var variables = new Dictionary<string, string>
        {
            [PoolConnectSettings.PoolIdVariable] = "garage",
            [PoolConnectSettings.UrlVariable] = "http://backend.test:8080",
            [PoolConnectSettings.TokenVariable] = "rpt_token",
            [PoolConnectSettings.FilesDirectoryVariable] = files.Root,
            [PoolSiloEndpointSettings.SiloPortVariable] = "11111",
            [PoolSiloEndpointSettings.GatewayPortVariable] = "30000",
            [PoolHealthSettings.PortVariable] = HealthPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (mirror is not null)
        {
            variables[PythonRuntime.ChoiceVariable] = "3.14";
            variables[PythonRuntime.SourceVariable] = mirror;
        }

        PoolConnectSettings.TryRead(name => variables.GetValueOrDefault(name), _ => null, out var settings, out var error).Should().BeTrue(error);
        var exits = new List<int>();
        var bound = new PoolExitBound(new FakeTimeProvider(), exits.Add, TextWriter.Null);
        var created = PoolProcess.TryCreate(
            settings!,
            [IPAddress.Parse("10.4.0.7")],
            clock ?? TimeProvider.System,
            loggers ?? NullLoggerFactory.Instance,
            bound,
            (backend, _) => Task.FromResult<IPoolSiloRun>(silo.Bind(backend)),
            new AnsweringHandler(backendAnswer),
            out var process,
            out error);
        created.Should().BeTrue(error);
        return (process!, exits);
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class ScriptedSilo : IPoolSiloRun
    {
        private readonly TaskCompletionSource read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource stopBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private PoolBackendClient? backend;

        public bool RefusedDuringStop { get; init; }

        public Task Read => read.Task;

        public Task StopBegan => stopBegan.Task;

        public Task Ended
        {
            get
            {
                read.TrySetResult();
                return never.Task;
            }
        }

        public ScriptedSilo Bind(PoolBackendClient client)
        {
            backend = client;
            return this;
        }

        public async ValueTask DisposeAsync()
        {
            stopBegan.TrySetResult();
            if (RefusedDuringStop)
            {
                try
                {
                    await backend!.PostAsync(PoolClusterRoutes.MembershipUpdate, CancellationToken.None);
                }
                catch (PoolTokenRevokedException)
                {
                }
            }
        }
    }

    private sealed class AnsweringHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(string.Empty) });
    }
}
