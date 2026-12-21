using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Tests.Files;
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

    private (PoolProcess Process, List<int> Exits) StartAsync(ScriptedSilo silo, HttpStatusCode backendAnswer)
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
        PoolConnectSettings.TryRead(name => variables.GetValueOrDefault(name), _ => null, out var settings, out var error).Should().BeTrue(error);
        var exits = new List<int>();
        var bound = new PoolExitBound(new FakeTimeProvider(), exits.Add, TextWriter.Null);
        var created = PoolProcess.TryCreate(
            settings!,
            [IPAddress.Parse("10.4.0.7")],
            TimeProvider.System,
            NullLoggerFactory.Instance,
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
