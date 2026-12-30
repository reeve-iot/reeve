using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Metrics;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost.Envelope;

internal sealed class PoolEnvelopeRuntime : IAsyncDisposable
{
    private const string BusyText = "This pool replica is handling too many calls.";
    private const string NamesFullText = "Too many backend processes are calling this pool replica at once; the calls of processes that are gone must end first.";

    private static readonly int Inbound = PoolCallLimits.MaxConcurrentInbound;

    private readonly ILogger logger;
    private readonly EnvelopeDispatcher instanceDispatcher;
    private readonly EnvelopeDispatcher scopeDispatcher;
    private readonly IReadOnlyList<object> owned;

    public PoolEnvelopeRuntime(PoolHandlerRegistry instanceHandlers, PoolHandlerRegistry scopeHandlers, PoolHandlerRegistry lifecycleHandlers, BindingHomes homes, TimeProvider clock, ILogger logger, PoolLifecycle lifecycle, IScopeHost scopes, IReadOnlyList<object>? owned = null)
    {
        Scopes = scopes;
        Homes = homes;
        Clock = clock;
        Lifecycle = lifecycle;
        this.logger = logger;
        LifecycleHandlers = lifecycleHandlers;
        instanceDispatcher = new EnvelopeDispatcher(instanceHandlers, clock, logger, Inbound, BusyText, NamesFullText);
        scopeDispatcher = new EnvelopeDispatcher(scopeHandlers, clock, logger, Inbound, BusyText, NamesFullText);
        this.owned = owned ?? [];
    }

    public BindingHomes Homes { get; }

    public IScopeHost Scopes { get; }

    public TimeProvider Clock { get; }

    public ILogger Logger => logger;

    public PoolLifecycle Lifecycle { get; }

    public PoolHandlerRegistry LifecycleHandlers { get; }

    public static PoolEnvelopeRuntime ForPool(
        IHostObservers observers,
        PoolFileDirectory filesDirectory,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        IInstanceCalls instanceCalls,
        IPoolObservations observations,
        string process,
        IReadOnlyList<IPoolInstanceEndpoints>? endpointSets = null,
        IReadOnlyList<IPoolTypeEndpoints>? typeEndpointSets = null,
        NativePluginSettings? native = null,
        string poolId = "")
    {
        var homes = new BindingHomes();
        var replicas = new HostReplicas(observers, homes, clock, loggerFactory.CreateLogger<HostReplicas>());
        replicas.Start();
        var caller = new GatedPoolCaller(new ObserverHostCaller(replicas, homes, clock, process), clock);
        var files = new PoolPluginFiles(filesDirectory, caller, clock, loggerFactory.CreateLogger<PoolPluginFiles>());
        var builds = new AssemblyBuilds(files, loggerFactory);
        var instances = new PoolInstanceHost(caller, replicas, builds, new PoolOutputLocators(observations, instanceCalls), clock, loggerFactory) { Homes = homes };
        var types = new PoolTypeHost(caller, replicas, builds, instances, clock, loggerFactory) { InstanceCalls = instanceCalls, Homes = homes };
        var plugins = new NativePluginHost(native ?? NativePluginSettings.Default, filesDirectory.PluginHomes, files, new LinkedServices(caller, instanceCalls, observations, replicas, homes, loggerFactory), clock);
        var instanceRuntime = new NativeInstanceRuntime(plugins, new PoolInstanceRuntime(instances));
        var scopeHost = new NativeScopeHost(plugins, types);
        var meters = new PluginMeterForwarder(caller, replicas, clock, loggerFactory.CreateLogger<PluginMeterForwarder>());
        meters.Start();
        var instanceHandlers = new PoolHandlerRegistry();
        var scopeHandlers = new PoolHandlerRegistry();
        var lifecycleHandlers = new PoolHandlerRegistry();
        PoolHandlerComposition.RegisterInstanceSide(new RoutedHandlers(new NativeHandlers(instanceHandlers, instanceRuntime.Find), lifecycleHandlers, EnvelopeTargets.InstanceLifecycle), instances, endpointSets ?? PoolEndpointSets.All);
        PoolHandlerComposition.RegisterTypeSide(new RoutedHandlers(new NativeHandlers(scopeHandlers, scopeHost.Find), lifecycleHandlers, EnvelopeTargets.ScopeManagement), instances, types, typeEndpointSets ?? PoolEndpointSets.Types);
        instanceHandlers.Seal();
        scopeHandlers.Seal();
        lifecycleHandlers.Seal();
        return new PoolEnvelopeRuntime(instanceHandlers, scopeHandlers, lifecycleHandlers, homes, clock, loggerFactory.CreateLogger<PoolEnvelopeRuntime>(), new PoolLifecycle(instanceRuntime, new HostInstanceSpecs(caller), PoolBuild.Current, poolId), scopeHost, [meters, plugins, types, instances, files, caller, replicas]);
    }

    public async Task<CallResult> CallInstanceAsync(Guid instanceId, PoolCall call, CancellationToken cancellationToken) =>
        InstanceSubject.TryBind(call.Payload, instanceId, out var bound)
            ? Answer(await instanceDispatcher.RunAsync(ContextOf(call, instanceId, null), bound, call.Deadline, cancellationToken).ConfigureAwait(false))
            : Refused("The call names another instance than the one it was sent to.");

    public async Task<CallResult> CallScopeAsync(string pluginTypeId, Guid subjectId, PoolCall call, CancellationToken cancellationToken) =>
        Answer(await scopeDispatcher.RunAsync(ContextOf(call, subjectId, pluginTypeId), call.Payload, call.Deadline, cancellationToken).ConfigureAwait(false));

    public async Task<CallResult> DescribeTypeAsync(TypeDescribe request, CancellationToken cancellationToken)
    {
        try
        {
            var build = new InstanceBuild(request.PluginTypeId, string.Empty, request.FilesDigest, 0, request.EntryPath);
            var described = await Lifecycle.Instances.DescribeAsync(build, request.HomeReplicaId, cancellationToken).ConfigureAwait(false);
            return new CallResult.Ok(JsonSerializer.SerializeToUtf8Bytes(described, PoolPluginJson.Default.PluginTypeDescriptor));
        }
        catch (PoolCallException exception)
        {
            return new CallResult.Failed(new Fault(exception.Code, exception.Message, exception.Data));
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            logger.LogWarning("A plugin type could not be described: {ExceptionType}.", exception.GetType().Name);
            return new CallResult.Failed(new Fault(PoolCallCodes.HandlerFailed, "The plugin type could not be described.", new Dictionary<string, string>()));
        }
    }

    public async Task<CallResult> OpenScopeAsync(ReadOnlyMemory<byte> opening, bool describe, CancellationToken cancellationToken)
    {
        try
        {
            return new CallResult.Ok(await Scopes.OpenAsync(opening, describe, cancellationToken).ConfigureAwait(false));
        }
        catch (PoolCallException exception)
        {
            return new CallResult.Failed(new Fault(exception.Code, exception.Message, exception.Data));
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            logger.LogWarning("A scope could not be opened: {ExceptionType}.", exception.GetType().Name);
            return new CallResult.Failed(new Fault(PoolCallCodes.HandlerFailed, "The scope could not be opened.", new Dictionary<string, string>()));
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var resource in owned)
        {
            switch (resource)
            {
                case IAsyncDisposable asynchronous:
                    await asynchronous.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable synchronous:
                    synchronous.Dispose();
                    break;
            }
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

        if (call.Caller is { } caller)
        {
            meta[PoolRequestMeta.Caller] = caller;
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
