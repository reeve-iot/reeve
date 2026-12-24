using Orleans;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Envelope;

internal interface IPoolObservations : IPoolOutputs
{
    Task<PoolObserved> ObserveAsync(CancellationToken cancellationToken);

    async Task<IReadOnlyList<PoolOutput>> IPoolOutputs.ListAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var observed = await ObserveAsync(cancellationToken).ConfigureAwait(false);
        return
        [
            .. from instance in observed.Instances
               let running = instance.State as InstanceState.Running
               where running is not null
                   && string.Equals(running.LoadedBuild.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase)
                   && running.Contracts.Contains(InstanceContracts.Output)
               select new PoolOutput(instance.InstanceId, running.Contracts.Contains(InstanceContracts.NotificationSink), PoolInstanceHealth.ReportOf(running.Health)),
        ];
    }
}

internal sealed class GrainPoolObservations(IGrainFactory grains, string poolId, TimeProvider clock) : IPoolObservations
{
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    public async Task<PoolObserved> ObserveAsync(CancellationToken cancellationToken)
    {
        PoolObserved? observed = null;
        var supervisor = grains.GetGrain<IPoolSupervisorGrain>(poolId);
        var result = await EnvelopeSend.RunAsync(
            async token =>
            {
                observed = await supervisor.Observe().WaitAsync(token).ConfigureAwait(false);
                return new CallResult.Ok(ReadOnlyMemory<byte>.Empty);
            },
            Bound,
            clock,
            cancellationToken).ConfigureAwait(false);
        return result switch
        {
            CallResult.Ok => observed ?? throw new InvalidOperationException("The supervisor answered without an observation."),
            CallResult.Failed failed => throw PoolCallException.Cut(failed.Fault.Code, failed.Fault.Message, failed.Fault.Data),
            CallResult.NotRunning => throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The pool supervisor is not running."),
            CallResult.Unreachable => throw new PoolCallException(PoolCallCodes.SessionEnded, "The pool supervisor could not be reached; the instances of the pool are not known."),
            CallResult.Unconfirmed => throw new PoolCallException(PoolCallCodes.DeadlineExceeded, "The pool supervisor did not answer in time; the instances of the pool are not known."),
            _ => throw new InvalidOperationException($"The call result {result.GetType().Name} is not a known case."),
        };
    }
}
