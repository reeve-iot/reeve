using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost.Envelope;

internal sealed class PoolEnvelopeRuntime : IAsyncDisposable
{
    private readonly EnvelopeDispatcher dispatcher;
    private readonly IReadOnlyList<IAsyncDisposable> owned;

    public PoolEnvelopeRuntime(PoolHandlerRegistry handlers, BindingHomes homes, TimeProvider clock, ILogger logger, IReadOnlyList<IAsyncDisposable>? owned = null)
    {
        Homes = homes;
        dispatcher = new EnvelopeDispatcher(handlers, clock, logger);
        this.owned = owned ?? [];
    }

    public BindingHomes Homes { get; }

    public static PoolEnvelopeRuntime ForPool(
        IHostObservers observers,
        PoolFileDirectory filesDirectory,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        IReadOnlyList<IPoolInstanceEndpoints>? endpointSets = null,
        IReadOnlyList<IPoolTypeEndpoints>? typeEndpointSets = null)
    {
        var homes = new BindingHomes();
        var caller = new ObserverHostCaller(observers, homes, clock);
        var files = new PoolPluginFiles(filesDirectory, caller, clock, loggerFactory.CreateLogger<PoolPluginFiles>());
        var instances = new PoolInstanceHost(caller, files, clock, loggerFactory);
        var types = new PoolTypeHost(caller, files, instances, clock, loggerFactory);
        var handlers = new PoolHandlerRegistry();
        PoolHandlerComposition.Register(handlers, instances, types, endpointSets ?? PoolEndpointSets.All, typeEndpointSets ?? PoolEndpointSets.Types);
        handlers.Seal();
        return new PoolEnvelopeRuntime(handlers, homes, clock, loggerFactory.CreateLogger<PoolEnvelopeRuntime>(), [types, instances, files]);
    }

    public async Task<CallResult> CallInstanceAsync(Guid instanceId, PoolCall call, CancellationToken cancellationToken)
    {
        if (!InstanceSubject.Names(call.Payload, instanceId))
        {
            return Refused("The call names another instance than the one it was sent to.");
        }

        return Answer(await dispatcher.RunAsync(ContextOf(call, instanceId, null), call.Payload, call.Deadline, cancellationToken).ConfigureAwait(false));
    }

    public async Task<CallResult> CallScopeAsync(string pluginTypeId, Guid subjectId, PoolCall call, CancellationToken cancellationToken) =>
        Answer(await dispatcher.RunAsync(ContextOf(call, subjectId, pluginTypeId), call.Payload, call.Deadline, cancellationToken).ConfigureAwait(false));

    public async ValueTask DisposeAsync()
    {
        foreach (var resource in owned)
        {
            await resource.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static PoolRequestContext ContextOf(PoolCall call, Guid subjectId, string? pluginTypeId)
    {
        var meta = new Dictionary<string, string> { [PoolRequestMeta.Subject] = subjectId.ToString("N") };
        if (call.Binding is { } binding)
        {
            meta[PoolRequestMeta.Binding] = binding.ToString("N");
        }

        if (pluginTypeId is not null)
        {
            meta[PoolRequestMeta.Type] = pluginTypeId;
        }

        return new PoolRequestContext(call.Target, meta);
    }

    private static CallResult Refused(string message) =>
        new CallResult.Failed(new Fault(PoolCallCodes.MalformedRequest, message, new Dictionary<string, string>()));

    private static CallResult Answer(EnvelopeOutcome outcome) => outcome switch
    {
        EnvelopeOutcome.Ok ok => new CallResult.Ok(ok.Payload),
        EnvelopeOutcome.Failed failed => new CallResult.Failed(new Fault(failed.Code, failed.Message, failed.Data)),
        _ => throw new InvalidOperationException($"The envelope outcome {outcome.GetType().Name} is not a known case."),
    };
}
