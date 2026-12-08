using System.Buffers.Text;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class ConnectedPoolProcessTests
{
    private const int HeartbeatSeconds = 5;
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly string token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task The_real_pool_host_connects_and_answers_a_ping()
    {
        await using var gateway = await LoopbackPoolGateway.StartAsync();
        await using var process = ConnectedPoolProcess.Start(Variables(gateway));
        var connection = await gateway.NextAsync();
        var stream = await connection.AcceptAsync();

        var result = await PoolHandshake.AcceptAsync(stream, stream, PoolBuild.Current, HeartbeatSeconds, _ => null, TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);
        await using var session = new PoolSession(stream, stream, new PoolSessionOptions(), TimeProvider.System, NullLogger.Instance);
        using var stop = new CancellationTokenSource();
        var run = session.RunAsync(stop.Token);
        var response = await session.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse);
        await session.CallAsync(PoolTargets.Shutdown, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty);
        await stop.CancelAsync();
        await run.WaitAsync(HangGuard);
        await stream.DisposeAsync();

        connection.Path.Should().Be("/ws/pools/garage");
        (connection.Authorization == "Bearer " + token).Should().BeTrue("the dial carries the bearer token");
        result.Hello!.ProcessId.Should().Be(process.ProcessId);
        response.ProcessId.Should().Be(process.ProcessId);
        response.Build.Should().Be(PoolBuild.Current);
        (await process.ExitCodeAsync()).Should().Be(0);
    }

    [Fact]
    public async Task It_exits_with_four_when_the_socket_closes()
    {
        await using var gateway = await LoopbackPoolGateway.StartAsync();
        await using var process = ConnectedPoolProcess.Start(Variables(gateway));
        var connection = await gateway.NextAsync();
        var stream = await connection.AcceptAsync();
        await PoolHandshake.AcceptAsync(stream, stream, PoolBuild.Current, HeartbeatSeconds, _ => null, TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);

        await stream.DisposeAsync();

        (await process.ExitCodeAsync()).Should().Be(4);
    }

    [Fact]
    public async Task It_exits_with_two_and_names_the_variable_when_the_url_is_missing()
    {
        var variables = new Dictionary<string, string>
        {
            ["REEVE_POOL_ID"] = "garage",
            ["REEVE_POOL_TOKEN"] = token,
        };
        await using var process = ConnectedPoolProcess.Start(variables);

        var exitCode = await process.ExitCodeAsync();

        exitCode.Should().Be(2);
        process.ErrorText.Contains(token, StringComparison.Ordinal).Should().BeFalse("the error text holds no secret");
        process.ErrorText.Should().Contain("REEVE_POOL_URL");
    }

    private Dictionary<string, string> Variables(LoopbackPoolGateway gateway) => new()
    {
        ["REEVE_POOL_ID"] = "garage",
        ["REEVE_POOL_URL"] = gateway.Address.ToString(),
        ["REEVE_POOL_TOKEN"] = token,
    };
}
