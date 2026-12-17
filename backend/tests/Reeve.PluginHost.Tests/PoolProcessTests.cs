using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.PluginHost.Tests.Files;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolProcessTests : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FilesTestDirectory files = new();
    private readonly CancellationTokenSource stop = new();
    private LoopbackPoolGateway? gateway;

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        stop.Dispose();
        if (gateway is not null)
        {
            await gateway.DisposeAsync();
        }

        files.Dispose();
    }

    [Fact]
    public async Task The_end_of_the_session_starts_the_stop_of_the_silo_and_not_before()
    {
        var silo = new ScriptedSilo();
        var (process, exits) = await StartAsync(silo, HttpStatusCode.NotFound);
        var run = process.RunAsync(stop.Token);
        var session = await AcceptSessionAsync();
        await silo.Read.WaitAsync(HangGuard);

        silo.StopBegan.IsCompleted.Should().BeFalse("the session still runs");
        await session.DisposeAsync();
        await silo.StopBegan.WaitAsync(HangGuard);

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
        exits.Should().BeEmpty();
    }

    [Fact]
    public async Task A_401_during_the_stop_of_the_silo_makes_the_process_exit_with_the_revoked_token_code()
    {
        var silo = new ScriptedSilo { RefusedDuringStop = true };
        var (process, _) = await StartAsync(silo, HttpStatusCode.Unauthorized);
        var run = process.RunAsync(stop.Token);
        var session = await AcceptSessionAsync();
        await silo.Read.WaitAsync(HangGuard);

        await session.DisposeAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.TokenRevoked);
    }

    private async Task<(PoolProcess Process, List<int> Exits)> StartAsync(ScriptedSilo silo, HttpStatusCode backendAnswer)
    {
        gateway = await LoopbackPoolGateway.StartAsync();
        var variables = new Dictionary<string, string>
        {
            [PoolConnectSettings.PoolIdVariable] = "garage",
            [PoolConnectSettings.UrlVariable] = gateway.Address.ToString(),
            [PoolConnectSettings.TokenVariable] = "rpt_token",
            [PoolConnectSettings.FilesDirectoryVariable] = files.Root,
            [PoolSiloEndpointSettings.SiloPortVariable] = "11111",
            [PoolSiloEndpointSettings.GatewayPortVariable] = "30000",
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

    private async Task<IAsyncDisposable> AcceptSessionAsync()
    {
        var connection = await gateway!.NextAsync().WaitAsync(HangGuard);
        var stream = await connection.AcceptAsync();
        var result = await PoolHandshake.AcceptAsync(stream, stream, PoolBuild.Current, 5, _ => null, new FakeTimeProvider(), CancellationToken.None).WaitAsync(HangGuard);
        result.Accepted.Should().BeTrue();
        return stream;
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
