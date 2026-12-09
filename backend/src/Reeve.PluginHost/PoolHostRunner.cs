using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Metrics;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost;

internal sealed record PoolHostRun(int ExitCode, bool SessionAccepted, string? Refusal, string? HostBuild = null, string? ShutdownReason = null);

public sealed partial class PoolHostRunner
{
    private const int MinimumHeartbeatSeconds = 1;
    private const int MaximumHeartbeatSeconds = 30;

    private readonly TimeProvider timeProvider;
    private readonly PoolExitBound exitBound;
    private readonly ILoggerFactory loggerFactory;
    private readonly IReadOnlyList<IPoolInstanceEndpoints> endpointSets;
    private readonly IReadOnlyList<IPoolTypeEndpoints> typeEndpointSets;
    private readonly PoolFileDirectory? filesDirectory;
    private readonly bool connectsFromOutside;
    private readonly ILogger logger;

    internal PoolHostRunner(TimeProvider timeProvider, ILoggerFactory loggerFactory, PoolExitBound exitBound, bool connectsFromOutside, IReadOnlyList<IPoolInstanceEndpoints>? endpointSets = null, IReadOnlyList<IPoolTypeEndpoints>? typeEndpointSets = null, PoolFileDirectory? filesDirectory = null)
    {
        this.connectsFromOutside = connectsFromOutside;
        this.timeProvider = timeProvider;
        this.exitBound = exitBound;
        this.filesDirectory = filesDirectory;
        this.loggerFactory = loggerFactory;
        this.endpointSets = endpointSets ?? PoolEndpointSets.All;
        this.typeEndpointSets = typeEndpointSets ?? PoolEndpointSets.Types;
        logger = loggerFactory.CreateLogger<PoolHostRunner>();
    }

    public async Task<int> RunAsync(Stream input, Stream output, PoolHostArguments arguments, CancellationToken cancellationToken)
    {
        var run = await RunOnceAsync(input, output, arguments.PoolId, arguments.PoolReplicaId, cancellationToken).ConfigureAwait(false);
        if (!run.SessionAccepted)
        {
            if (run.ExitCode == PoolHostExitCodes.HandshakeRefused)
            {
                LogHandshakeRefused(logger, run.Refusal, PoolBuild.Current, run.HostBuild!);
            }
            else if (run.ExitCode == PoolHostExitCodes.SessionLost)
            {
                LogHandshakeFailed(logger, run.Refusal!);
            }
        }

        return run.ExitCode;
    }

    internal async Task<PoolHostRun> RunOnceAsync(Stream input, Stream output, string poolId, Guid replicaId, CancellationToken cancellationToken, Action<string>? accepted = null)
    {
        var hello = new PoolHello(PoolBuild.Current, poolId, replicaId, Environment.ProcessId);
        PoolHelloAck ack;
        try
        {
            ack = await PoolHandshake.SendHelloAsync(input, output, hello, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (PoolProtocolException exception)
        {
            return new PoolHostRun(PoolHostExitCodes.SessionLost, false, exception.Code);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PoolHostRun(PoolHostExitCodes.Ok, false, null);
        }

        if (!ack.Accepted)
        {
            return new PoolHostRun(PoolHostExitCodes.HandshakeRefused, false, ack.Refusal, ack.HostBuild);
        }

        if (ack.HeartbeatSeconds is < MinimumHeartbeatSeconds or > MaximumHeartbeatSeconds)
        {
            LogHeartbeatOutOfRange(logger, ack.HeartbeatSeconds);
            return new PoolHostRun(PoolHostExitCodes.SessionLost, true, null);
        }

        accepted?.Invoke(ack.HostBuild);
        var heartbeat = TimeSpan.FromSeconds(ack.HeartbeatSeconds);
        var options = new PoolSessionOptions { HeartbeatInterval = heartbeat, LivenessTimeout = heartbeat * PoolLiveness.Multiple };
        var shutdownRequested = false;
        await using var session = new PoolSession(input, output, options, timeProvider, loggerFactory.CreateLogger<PoolSession>());
        session.Handle(
            PoolTargets.Ping,
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolPingResponse,
            (_, _, _) => Task.FromResult(new PoolPingResponse(Environment.ProcessId, PoolBuild.Current)));
        string? shutdownReason = null;
        session.Handle(
            PoolTargets.Shutdown,
            PoolProtocolJson.Default.PoolShutdown,
            PoolProtocolJson.Default.PoolEmpty,
            (request, _, _) =>
            {
                var printable = request.Reason is null ? null : PoolPrintable.Cut(request.Reason, PoolCallLimits.MaxShutdownReasonLength).Trim();
                Volatile.Write(ref shutdownReason, string.IsNullOrEmpty(printable) ? null : printable);
                Volatile.Write(ref shutdownRequested, true);
                return Task.FromResult(new PoolEmpty());
            });

        using var caller = new GatedPoolCaller(session, timeProvider);
        await using var files = new PoolPluginFiles(filesDirectory, caller, timeProvider, loggerFactory.CreateLogger<PoolPluginFiles>());
        await using var meters = new PluginMeterForwarder(caller, timeProvider, loggerFactory.CreateLogger<PluginMeterForwarder>());
        await using var instances = new PoolInstanceHost(caller, files, timeProvider, loggerFactory, connectsFromOutside: connectsFromOutside);
        await using var types = new PoolTypeHost(caller, files, instances, timeProvider, loggerFactory, connectsFromOutside: connectsFromOutside);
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
            if (session.LivenessLostWhileFrameArriving)
            {
                LogSessionLostFrameArriving(logger, end);
            }
            else
            {
                LogSessionLost(logger, end);
            }
        }

        return new PoolHostRun(exitCode, true, null, ShutdownReason: Volatile.Read(ref shutdownReason));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The handshake failed with {Code}.")]
    private static partial void LogHandshakeFailed(ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "The host refused the handshake with {Refusal}. This pool is build {PoolBuild}, the host is build {HostBuild}.")]
    private static partial void LogHandshakeRefused(ILogger logger, string? refusal, string poolBuild, string hostBuild);

    [LoggerMessage(Level = LogLevel.Error, Message = "The host asked for a heartbeat of {HeartbeatSeconds} seconds, which is outside 1 to 30.")]
    private static partial void LogHeartbeatOutOfRange(ILogger logger, int heartbeatSeconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "The session ended with {End}.")]
    private static partial void LogSessionLost(ILogger logger, PoolSessionEnd end);

    [LoggerMessage(Level = LogLevel.Error, Message = "The session ended with {End}; a frame was still arriving; the link between the pool and the backend is too slow for a pool.")]
    private static partial void LogSessionLostFrameArriving(ILogger logger, PoolSessionEnd end);
}
