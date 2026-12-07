using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Metrics;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost;

public sealed partial class PoolHostRunner
{
    private const int MinimumHeartbeatSeconds = 1;
    private const int MaximumHeartbeatSeconds = 30;

    private readonly TimeProvider timeProvider;
    private readonly PoolExitBound exitBound;
    private readonly ILoggerFactory loggerFactory;
    private readonly IReadOnlyList<IPoolInstanceEndpoints> endpointSets;
    private readonly IReadOnlyList<IPoolTypeEndpoints> typeEndpointSets;
    private readonly ILogger logger;

    internal PoolHostRunner(TimeProvider timeProvider, ILoggerFactory loggerFactory, PoolExitBound exitBound, IReadOnlyList<IPoolInstanceEndpoints>? endpointSets = null, IReadOnlyList<IPoolTypeEndpoints>? typeEndpointSets = null)
    {
        this.timeProvider = timeProvider;
        this.exitBound = exitBound;
        this.loggerFactory = loggerFactory;
        this.endpointSets = endpointSets ?? PoolEndpointSets.All;
        this.typeEndpointSets = typeEndpointSets ?? PoolEndpointSets.Types;
        logger = loggerFactory.CreateLogger<PoolHostRunner>();
    }

    public async Task<int> RunAsync(Stream input, Stream output, PoolHostArguments arguments, CancellationToken cancellationToken)
    {
        var hello = new PoolHello(PoolBuild.Current, arguments.PoolId, arguments.PoolReplicaId, Environment.ProcessId);
        PoolHelloAck ack;
        try
        {
            ack = await PoolHandshake.SendHelloAsync(input, output, hello, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (PoolProtocolException exception)
        {
            LogHandshakeFailed(logger, exception.Code);
            return PoolHostExitCodes.SessionLost;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PoolHostExitCodes.Ok;
        }

        if (!ack.Accepted)
        {
            LogHandshakeRefused(logger, ack.Refusal, PoolBuild.Current, ack.HostBuild);
            return PoolHostExitCodes.HandshakeRefused;
        }

        if (ack.HeartbeatSeconds is < MinimumHeartbeatSeconds or > MaximumHeartbeatSeconds)
        {
            LogHeartbeatOutOfRange(logger, ack.HeartbeatSeconds);
            return PoolHostExitCodes.SessionLost;
        }

        var heartbeat = TimeSpan.FromSeconds(ack.HeartbeatSeconds);
        var options = new PoolSessionOptions { HeartbeatInterval = heartbeat, LivenessTimeout = heartbeat * PoolLiveness.Multiple };
        var shutdownRequested = false;
        await using var session = new PoolSession(input, output, options, timeProvider, loggerFactory.CreateLogger<PoolSession>());
        session.Handle(
            PoolTargets.Ping,
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolPingResponse,
            (_, _, _) => Task.FromResult(new PoolPingResponse(Environment.ProcessId, PoolBuild.Current)));
        session.Handle(
            PoolTargets.Shutdown,
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            (_, _, _) =>
            {
                Volatile.Write(ref shutdownRequested, true);
                return Task.FromResult(new PoolEmpty());
            });

        using var caller = new GatedPoolCaller(session, timeProvider);
        await using var meters = new PluginMeterForwarder(caller, timeProvider, loggerFactory.CreateLogger<PluginMeterForwarder>());
        await using var instances = new PoolInstanceHost(caller, timeProvider, loggerFactory);
        await using var types = new PoolTypeHost(caller, instances, timeProvider, loggerFactory);
        instances.Register(session);
        foreach (var endpoints in endpointSets)
        {
            endpoints.Register(session, instances);
        }

        types.Register(session);
        foreach (var endpoints in typeEndpointSets)
        {
            endpoints.Register(session, types, instances);
        }

        meters.Start();
        var end = await session.RunAsync(cancellationToken).ConfigureAwait(false);
        var exitCode = end == PoolSessionEnd.Closed || Volatile.Read(ref shutdownRequested)
            ? PoolHostExitCodes.Ok
            : PoolHostExitCodes.SessionLost;
        exitBound.Arm(exitCode);
        var sessionEnd = new TeardownClock(PoolInstanceHost.ShutdownBudget, timeProvider);
        await types.CloseAllAsync(sessionEnd).ConfigureAwait(false);
        await instances.StopAllAsync(sessionEnd).ConfigureAwait(false);
        if (exitCode == PoolHostExitCodes.SessionLost)
        {
            LogSessionLost(logger, end);
        }

        return exitCode;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The handshake failed with {Code}.")]
    private static partial void LogHandshakeFailed(ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "The host refused the handshake with {Refusal}. This pool is build {PoolBuild}, the host is build {HostBuild}.")]
    private static partial void LogHandshakeRefused(ILogger logger, string? refusal, string poolBuild, string hostBuild);

    [LoggerMessage(Level = LogLevel.Error, Message = "The host asked for a heartbeat of {HeartbeatSeconds} seconds, which is outside 1 to 30.")]
    private static partial void LogHeartbeatOutOfRange(ILogger logger, int heartbeatSeconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "The session ended with {End}.")]
    private static partial void LogSessionLost(ILogger logger, PoolSessionEnd end);
}
