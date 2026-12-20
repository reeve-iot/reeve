using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal sealed class PoolHostObserver : IPoolHostObserver, IDisposable
{
    private readonly CancellationTokenSource ended = new();
    private readonly EnvelopeDispatcher dispatcher;

    public PoolHostObserver(PoolReplicaId replicaId, IEnumerable<IPoolHostEndpoints> endpoints, TimeProvider clock, ILogger logger)
    {
        ReplicaId = replicaId;
        var handlers = new PoolHandlerRegistry(ended.Token);
        foreach (var endpoint in endpoints)
        {
            endpoint.Register(handlers, replicaId);
        }

        handlers.Seal();
        dispatcher = new EnvelopeDispatcher(handlers, clock, logger, PoolCallLimits.MaxConcurrentInbound, "This backend replica is handling too many host calls.", "Too many pool processes are calling this backend replica at once; the calls of processes that are gone must end first.");
    }

    public PoolReplicaId ReplicaId { get; }

    public int TrackedCallers => dispatcher.TrackedCallers;

    public int InFlightOf(string? caller) => dispatcher.InFlightOf(caller);

    public async Task<CallResult> HostCall(HostCall call, CancellationToken cancellationToken = default) =>
        Answer(await dispatcher.RunAsync(ContextOf(call), call.Payload, call.Deadline, cancellationToken).ConfigureAwait(false));

    public void Dispose()
    {
        ended.Cancel();
        ended.Dispose();
    }

    private static PoolRequestContext ContextOf(HostCall call)
    {
        var meta = new Dictionary<string, string>();
        if (call.Binding is { } binding)
        {
            meta[PoolRequestMeta.Binding] = binding.ToString("N");
        }

        if (call.Caller is { } caller)
        {
            meta[PoolRequestMeta.Caller] = caller;
        }

        return new PoolRequestContext(call.Target, meta);
    }

    private static CallResult Answer(EnvelopeOutcome outcome) => outcome switch
    {
        EnvelopeOutcome.Ok ok => new CallResult.Ok(ok.Payload),
        EnvelopeOutcome.Failed failed => new CallResult.Failed(new Fault(failed.Code, failed.Message, failed.Data)),
        _ => throw new InvalidOperationException($"The envelope outcome {outcome.GetType().Name} is not a known case."),
    };
}
