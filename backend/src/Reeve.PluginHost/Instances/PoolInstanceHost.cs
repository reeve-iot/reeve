using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Loading;
using Reeve.PluginPackaging.Loading;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Instances;

public sealed partial class PoolInstanceHost : IAsyncDisposable
{
    public static readonly TimeSpan ShutdownBudget = PoolDeadlines.ShutdownTeardown;

    public static readonly TimeSpan LateStopBudget = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, PoolInstanceSlot> slots = new();
    private readonly IPoolCaller host;
    private readonly IHostReplicas replicas;
    private readonly PoolPluginFiles files;
    private readonly TimeProvider timeProvider;
    private readonly ILoggerFactory loggerFactory;
    private readonly PluginTypeDescriber describer;
    private readonly ILogger logger;

    private readonly PoolOutputLocators outputLocators;

    private bool stopping;
    private TeardownClock? shutdownClock;

    internal PoolInstanceHost(IPoolCaller host, IHostReplicas replicas, PoolPluginFiles files, PoolOutputLocators outputLocators, TimeProvider timeProvider, ILoggerFactory loggerFactory)
    {
        this.host = host;
        this.replicas = replicas;
        this.outputLocators = outputLocators;
        this.files = files;
        this.timeProvider = timeProvider;
        this.loggerFactory = loggerFactory;
        describer = new PluginTypeDescriber(loggerFactory.CreateLogger<PluginTypeDescriber>());
        logger = loggerFactory.CreateLogger<PoolInstanceHost>();
    }

    internal Action<PluginLoadContext>? ContextCreated { get; init; }

    internal Envelope.BindingHomes? Homes { get; init; }

    internal IOutputPluginLocator OutputPluginsOf(string pluginTypeId) => outputLocators.For(this, pluginTypeId);

    internal StepHostServices OpenStepServices(Guid instanceId, StepScope scope)
    {
        var loan = scope is { HomeReplicaId: { } home } && Homes is { } homes
            ? homes.Lend(scope.BindingId, home, scope.HomeIncarnation)
            : null;
        try
        {
            var identity = new HostCallIdentity(instanceId, scope.BindingId, PoolOwners.Type(scope.Grant.PluginTypeId), ForInstance: false);
            var services = new PoolHostServices(identity, scope.Grant, host, replicas, timeProvider, loggerFactory, outputPlugins: OutputPluginsOf(scope.Grant.PluginTypeId));
            return new StepHostServices(services, loan);
        }
        catch
        {
            loan?.Dispose();
            throw;
        }
    }

    public void Register(IPoolHandlers handlers)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var instance = PoolPluginJson.Default.InstanceRef;
        var health = PoolPluginJson.Default.PluginHealthReport;

        handlers.Handle(
            LifecycleTargets.Describe,
            PoolPluginJson.Default.DescribeTypeRequest,
            PoolPluginJson.Default.PluginTypeDescriptor,
            (request, _, token) => DescribeAsync(request, token));
        handlers.Handle(LifecycleTargets.Create, PoolPluginJson.Default.CreateInstanceRequest, PoolPluginJson.Default.CreateInstanceResponse, (request, _, token) => CreateAsync(request, token));
        handlers.Handle(LifecycleTargets.Start, instance, PoolPluginJson.Default.StartInstanceResponse, (request, _, token) => StartInstanceAsync(request.InstanceId, token));
        handlers.Handle(LifecycleTargets.Menu, instance, PoolPluginJson.Default.InstanceMenu, (request, _, token) => Find(request.InstanceId).MenuAsync(token));
        handlers.Handle(LifecycleTargets.Stop, instance, empty, async (request, _, token) =>
        {
            await Find(request.InstanceId).StopAsync(token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        handlers.Handle(LifecycleTargets.Dispose, instance, empty, async (request, _, token) =>
        {
            await DisposeInstanceAsync(request.InstanceId, token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        handlers.Handle(LifecycleTargets.Health, instance, health, (request, _, token) => HealthOfAsync(request.InstanceId, token));
        handlers.Handle(InputTargets.Resync, PoolPluginJson.Default.ResyncRequest, empty, async (request, _, token) =>
        {
            await Find(request.InstanceId).ResyncAsync(token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        handlers.Handle(InputTargets.Command, PoolPluginJson.Default.RawCommandRequest, empty, async (request, _, token) =>
        {
            await Find(request.InstanceId).CommandAsync(request, token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        handlers.Handle(InputTargets.TypedCommand, PoolPluginJson.Default.TypedCommandRequest, empty, async (request, _, token) =>
        {
            await Find(request.InstanceId).TypedCommandAsync(request, token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        handlers.Handle(
            InputTargets.Redescribe,
            PoolPluginJson.Default.RedescribeRequest,
            PoolPluginJson.Default.RedescribeAnswer,
            (request, _, token) => Find(request.InstanceId).RedescribeAsync(request, token));
        handlers.Handle(SinkTargets.Notify, PoolPluginJson.Default.NotifyRequest, empty, async (request, _, token) =>
        {
            await Find(request.InstanceId).NotifyAsync(request, token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        handlers.Handle(
            SinkTargets.TestNotify,
            PoolPluginJson.Default.NotifyRequest,
            PoolPluginJson.Default.TestNotifyResponse,
            (request, _, token) => Find(request.InstanceId).TestNotifyAsync(request, token));
    }

    internal Task<StartInstanceResponse> StartInstanceAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Find(instanceId).StartAsync(timeProvider, cancellationToken);

    internal Task<PluginHealthReport> HealthOfAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Find(instanceId).HealthAsync(cancellationToken);

    internal async Task DisposeInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (slots.TryGetValue(instanceId, out var slot))
        {
            await DisposeSlotAsync(slot, new TeardownClock(PoolDeadlines.Teardown, timeProvider), cancellationToken).ConfigureAwait(false);
        }
    }

    internal bool IsDrainable(Guid instanceId) =>
        slots.TryGetValue(instanceId, out var slot) && slot.TryLive() is { } live && live.Capabilities.Contracts.Contains(InstanceContracts.Drain);

    internal async Task<PluginTypeDescriptor> DescribeAsync(DescribeTypeRequest request, CancellationToken cancellationToken, string? home = null)
    {
        var build = await files.EnsureAsync(request.PluginTypeId, request.FilesDigest, cancellationToken, home).ConfigureAwait(false);
        return await PluginCalls.RunAsync(
            _ => Task.FromResult(PoolLoadFailures.Translate(() => describer.Describe(PathToLoad(build, request.AssemblyPath), request.PluginTypeId))),
            cancellationToken).ConfigureAwait(false);
    }

    private static string PathToLoad(FetchedBuild build, string assemblyPath)
    {
        build.Check();
        return build.PathOf(assemblyPath);
    }

    internal async Task StopAllAsync(TeardownClock clock)
    {
        Volatile.Write(ref shutdownClock, clock);
        Volatile.Write(ref stopping, true);
        var ending = slots.Values.Where(slot => slot.TryClaimShutdown()).Select(slot => StopAndDisposeAsync(slot, clock)).ToList();
        if (ending.Count == 0)
        {
            return;
        }

        if (!await clock.WaitAsync(Task.WhenAll(ending)).ConfigureAwait(false))
        {
            LogShutdownBudgetExceeded(logger, clock.Budget);
        }
    }

    public async ValueTask DisposeAsync() =>
        await StopAllAsync(Volatile.Read(ref shutdownClock) ?? new TeardownClock(ShutdownBudget, timeProvider)).ConfigureAwait(false);

    internal IReadOnlyCollection<Guid> InstanceIds => slots.Keys.ToArray();

    internal IReadOnlyList<PoolInstanceSlot> SlotsSnapshot() => slots.Values.ToArray();

    internal PoolHostServices? HostServicesOf(Guid instanceId) =>
        slots.TryGetValue(instanceId, out var slot) ? slot.TryHostServices() : null;

    internal string? PluginTypeIdOf(Guid instanceId) =>
        slots.TryGetValue(instanceId, out var slot) && slot.TryLive() is { } instance ? instance.PluginTypeId : null;

    internal IRepairFlowFactory? RepairFactoryOf(Guid instanceId, string pluginTypeId) =>
        slots.TryGetValue(instanceId, out var slot)
            && slot.TryRunning() is { } instance
            && string.Equals(instance.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase)
            ? instance.Factory as IRepairFlowFactory
            : null;

    internal IPeerCallHandler PeerHandlerOf(Guid instanceId) => Find(instanceId).PeerHandler;

    internal T ContractOf<T>(Guid instanceId)
        where T : class => Find(instanceId).Contract<T>();

    internal OAuthRefreshContext? RefreshContextOf(Guid instanceId) => Find(instanceId).RefreshContext;

    internal bool IsCreating(Guid instanceId) =>
        slots.TryGetValue(instanceId, out var slot) && slot.Presence == PoolInstanceSlot.SlotPresence.Present && slot.TryLive() is null;

    internal PoolHostServices? HostServicesUnlessGone(Guid instanceId) =>
        slots.TryGetValue(instanceId, out var slot) ? slot.TryHostServicesUnlessGone() : null;

    internal Task InvokePluginAsync(Guid instanceId, Func<CancellationToken, Task> call, CancellationToken cancellationToken)
    {
        _ = Find(instanceId);
        return PluginCalls.RunAsync(call, cancellationToken);
    }

    internal Task<T> InvokePluginAsync<T>(Guid instanceId, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        _ = Find(instanceId);
        return PluginCalls.RunAsync(call, cancellationToken);
    }

    internal Task WhenCopyEnded(Guid instanceId) =>
        slots.TryGetValue(instanceId, out var slot) ? slot.Ended : Task.CompletedTask;

    private async Task StopAndDisposeAsync(PoolInstanceSlot slot, TeardownClock clock)
    {
        try
        {
            await slot.Creation.ConfigureAwait(false);
            if (slot.TryLive() is { } live)
            {
                await live.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            LogStopFailed(logger, exception, slot.InstanceId);
        }

        try
        {
            await DisposeSlotAsync(slot, clock, CancellationToken.None).ConfigureAwait(false);
            await slot.Ended.ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.DeadlineExceeded)
        {
        }
        catch (Exception exception)
        {
            LogDisposeFailed(logger, exception, slot.InstanceId);
        }
    }

    private async Task DisposeSlotAsync(PoolInstanceSlot slot, TeardownClock shared, CancellationToken cancellationToken)
    {
        var clock = shared.Fork();
        clock.Enter("the creation of the instance");
        var creation = slot.Creation.WaitAsync(cancellationToken);
        if (!await clock.WaitAsync(creation).ConfigureAwait(false))
        {
            slot.WantDispose();
            _ = DisposeAfterCreationAsync(slot);
            var overran = clock.Overran($"the instance {slot.InstanceId:N}");
            LogTeardownOverran(logger, overran.Message);
            throw overran;
        }

        await creation.ConfigureAwait(false);
        if (slot.BeginDispose() is not { } ticket)
        {
            return;
        }

        if (ticket.IsDeferred)
        {
            _ = DisposeWhenCallsEndedAsync(slot, ticket);
            return;
        }

        await DisposeTicketAsync(slot, ticket.Instance, ticket.Call!, clock, cancellationToken).ConfigureAwait(false);
    }

    private async Task DisposeTicketAsync(PoolInstanceSlot slot, PoolInstance instance, LifecycleCall call, TeardownClock clock, CancellationToken cancellationToken)
    {
        try
        {
            await instance.DisposeAsync(call, clock, logger, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.Retire();
        }
    }

    private async Task DisposeAfterCreationAsync(PoolInstanceSlot slot)
    {
        try
        {
            await slot.Creation.ConfigureAwait(false);
            await DisposeSlotAsync(slot, new TeardownClock(LateStopBudget, timeProvider), CancellationToken.None).ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.DeadlineExceeded)
        {
        }
        catch (Exception exception)
        {
            LogDisposeFailed(logger, exception, slot.InstanceId);
        }
    }

    private async Task DisposeWhenCallsEndedAsync(PoolInstanceSlot slot, DisposalTicket ticket)
    {
        try
        {
            await Task.WhenAll(ticket.InFlight.Select(call => call.Ended)).ConfigureAwait(false);
            await DisposeTicketAsync(slot, ticket.Instance, slot.ContinueDispose(), new TeardownClock(LateStopBudget, timeProvider), CancellationToken.None).ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.DeadlineExceeded)
        {
        }
        catch (Exception exception)
        {
            LogDisposeFailed(logger, exception, slot.InstanceId);
        }
    }

    private PoolInstance Find(Guid instanceId) =>
        slots.TryGetValue(instanceId, out var slot)
            ? slot.Live()
            : throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not running in this pool.");

    private PoolInstanceSlot Reserve(Guid instanceId)
    {
        var slot = new PoolInstanceSlot(instanceId, Remove);
        while (!slots.TryAdd(instanceId, slot))
        {
            if (slots.TryGetValue(instanceId, out var existing))
            {
                switch (existing.Presence)
                {
                    case PoolInstanceSlot.SlotPresence.Gone:
                        Remove(existing);
                        continue;
                    case PoolInstanceSlot.SlotPresence.Ending:
                        throw new PoolCallException(PluginCallCodes.PreviousCopyRunning, $"A lifecycle call of an earlier copy of the instance {instanceId:N} is still running.");
                    default:
                        throw InstanceExists(instanceId);
                }
            }
        }

        return slot;
    }

    private void Remove(PoolInstanceSlot slot) =>
        slots.TryRemove(new KeyValuePair<Guid, PoolInstanceSlot>(slot.InstanceId, slot));

    internal async Task<CreateInstanceResponse> CreateAsync(CreateInstanceRequest request, CancellationToken cancellationToken)
    {
        var slot = Reserve(request.InstanceId);
        return await PluginCalls.RunAsync(token => CreateInSlotAsync(request, slot, token), cancellationToken).ConfigureAwait(false);
    }

    private async Task<CreateInstanceResponse> CreateInSlotAsync(CreateInstanceRequest request, PoolInstanceSlot slot, CancellationToken cancellationToken)
    {
        try
        {
            if (Volatile.Read(ref stopping))
            {
                throw new PoolCallException(PluginCallCodes.PluginFailed, "The pool is shutting down and creates no instances.");
            }

            var build = await files.EnsureAsync(request.Grant.PluginTypeId, request.Grant.FilesDigest, cancellationToken).ConfigureAwait(false);

            var services = new PoolHostServices(
                new HostCallIdentity(request.InstanceId, request.BindingId, PoolOwners.Instance(request.InstanceId), true),
                request.Grant,
                host,
                replicas,
                timeProvider,
                loggerFactory,
                outputPlugins: OutputPluginsOf(request.Grant.PluginTypeId));
            PoolInstance instance;
            try
            {
                instance = Load(request, services, slot, build);
            }
            catch
            {
                await services.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            slot.Publish(instance, services);
            return new CreateInstanceResponse(instance.Capabilities);
        }
        catch
        {
            slot.Abort();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PoolInstance Load(CreateInstanceRequest request, PoolHostServices services, PoolInstanceSlot slot, FetchedBuild build)
    {
        PluginLoadContext? context = null;
        try
        {
            var assemblyPath = PathToLoad(build, request.Grant.AssemblyPath);
            context = NewContext(request, assemblyPath);
            ContextCreated?.Invoke(context);
            var assembly = PoolFactoryScan.LoadAssembly(context, assemblyPath);
            PoolFactoryScan.ReportPartialLoad(assembly, logger);
            var factory = PoolFactoryScan.Find(assembly, request.Grant.PluginTypeId);
            var (plugin, capabilities) = Create(factory, request, services);
            services.Facades.Attach(plugin);
            return new PoolInstance(request.InstanceId, request.Grant.PluginTypeId, factory, plugin, context, services, slot, capabilities);
        }
        catch (PoolCallException exception) when (PoolFactoryScan.LogIfNotLoadable(exception, logger))
        {
            throw;
        }
        catch
        {
            context?.Retire();
            throw;
        }
    }

    private static PluginLoadContext NewContext(CreateInstanceRequest request, string assemblyPath) =>
        PoolFactoryScan.Open(assemblyPath, $"Plugin.{request.Grant.PluginTypeId}.{request.InstanceId:N}");

    private static (IReevePlugin Plugin, InstanceCapabilities Capabilities) Create(IPluginFactory factory, CreateInstanceRequest request, PoolHostServices services)
    {
        try
        {
            var plugin = factory.Create(request.InstanceId, request.Config, services);
            return (plugin, PoolInstance.CapabilitiesOf(plugin));
        }
        catch (Exception exception)
        {
            throw new PoolCallException(
                PluginCallCodes.FactoryFailed,
                $"The factory {factory.GetType().FullName} failed to create the instance: {PluginFailureText.MessageOf(exception.GetBaseException())}");
        }
    }

    private static PoolCallException InstanceExists(Guid instanceId) =>
        new(PluginCallCodes.InstanceExists, $"The instance {instanceId:N} already exists in this pool.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Text}")]
    private static partial void LogTeardownOverran(ILogger logger, string text);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stopping the plugin instances did not end within {Budget}.")]
    private static partial void LogShutdownBudgetExceeded(ILogger logger, TimeSpan budget);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stopping the instance {InstanceId} failed.")]
    private static partial void LogStopFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disposing the instance {InstanceId} failed.")]
    private static partial void LogDisposeFailed(ILogger logger, Exception exception, Guid instanceId);
}
