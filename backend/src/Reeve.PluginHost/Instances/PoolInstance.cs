using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginAbstractions.Reload;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Loading;
using Reeve.PluginPackaging.Loading;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed partial class PoolInstance(
    Guid instanceId,
    string pluginTypeId,
    IPluginFactory factory,
    IReevePlugin plugin,
    PluginLoadContext context,
    PoolHostServices services,
    PoolInstanceSlot slot,
    Action<OAuthRefreshContext?> forwardRefreshContext,
    InstanceCapabilities capabilities)
{
    private const int NotStarted = 0;
    private const int Started = 1;
    private const int StopBegun = 2;
    private const string StopStep = "the plugin's StopAsync";
    private const string DisposeStep = "the plugin's DisposeAsync";

    private readonly Lock healthGate = new();
    private Task<PluginHealthReport>? healthRead;
    private Task<InstanceMenu>? menuRead;
    private int lifecycle;

    public InstanceCapabilities Capabilities { get; } = capabilities;

    public string PluginTypeId => pluginTypeId;

    public IPluginFactory Factory => factory;

    public bool IsRunning => Volatile.Read(ref lifecycle) == Started;

    public IOutputPlugin? OutputPlugin => plugin as IOutputPlugin;

    public IPeerCallHandler PeerHandler =>
        Has(InstanceContracts.PeerCalls) && plugin is IPeerCallHandler handler ? handler : throw CapabilityMissing();

    public static InstanceCapabilities CapabilitiesOf(IReevePlugin plugin)
    {
        var contracts = new List<string>();
        void Add(bool present, string contract)
        {
            if (present)
            {
                contracts.Add(contract);
            }
        }

        Add(plugin is IInputPlugin, InstanceContracts.Input);
        Add(plugin is IInputPlugin { SupportsTypedCommands: true }, InstanceContracts.InputTypedCommands);
        Add(plugin is IInputPlugin { SupportsRedescribe: true }, InstanceContracts.InputRedescribe);
        Add(plugin is IOutputPlugin, InstanceContracts.Output);
        Add(plugin is INotificationSink, InstanceContracts.NotificationSink);
        Add(plugin is IPeerCallHandler { ExposesPeerCalls: true }, InstanceContracts.PeerCalls);
        Add(plugin is IPluginViewProvider, InstanceContracts.Views);
        Add(plugin is IPluginNavigationProvider, InstanceContracts.Navigation);
        Add(plugin is IInstanceActionFlowProvider, InstanceContracts.Actions);
        Add(plugin is IPluginDiagnostics, InstanceContracts.Diagnostics);
        Add(plugin is IPluginDiagnosticsView, InstanceContracts.DiagnosticsView);
        Add(plugin is IDiscoveryProvider, InstanceContracts.Discovery);
        Add(plugin is IDeviceOnboardingProvider, InstanceContracts.Onboarding);
        Add(plugin is IHttpEndpointPlugin, InstanceContracts.HttpEndpoint);
        Add(plugin is IDeviceSourceRemovalHandler, InstanceContracts.SourceRemoval);
        Add(plugin is ICameraWebRtcSource, InstanceContracts.CameraWebRtc);
        Add(plugin is ICameraMediaSource, InstanceContracts.CameraMedia);
        Add(plugin is ICameraPlaneIngestSource, InstanceContracts.CameraPlaneIngest);
        Add(plugin is IAdapterTelemetryIngestor, InstanceContracts.AdapterTelemetry);
        Add(plugin is IAdapterDataFrameIngestor, InstanceContracts.AdapterDataFrames);
        Add(plugin is IAdapterObservationConsumer, InstanceContracts.Observation);
        Add(plugin is IAdapterObservationCheckpointSource, InstanceContracts.ObservationCheckpoints);
        Add(plugin is IPluginDrainable, InstanceContracts.Drain);
        var onboarding = plugin as IDeviceOnboardingProvider;
        var observation = plugin as IAdapterObservationConsumer;
        return new InstanceCapabilities(
            contracts,
            new InstanceFacts(
                (plugin as IDiscoveryProvider)?.ProviderType,
                onboarding?.OnboardingKind,
                onboarding?.DisplayName,
                observation?.ObservedDataKinds.ToList(),
                (int?)observation?.ObservedTelemetry,
                PluginAssemblyVersion.Of(plugin.GetType().Assembly)));
    }

    public T Contract<T>()
        where T : class =>
        plugin as T ?? throw CapabilityMissing();

    private InstanceMenu ReadMenu()
    {
        var failures = new List<MenuFailure>();
        var views = ReadMember(InstanceContracts.Views, MenuFailure.Views, failures, view => view is { ViewId: not null, Label: not null }, () => ((IPluginViewProvider)plugin).Views.ToList());
        var navigation = ReadMember(
            InstanceContracts.Navigation,
            MenuFailure.Navigation,
            failures,
            entry => entry is { Label: not null, ViewId: not null },
            () => ((IPluginNavigationProvider)plugin).NavigationEntries.Select(entry => new MenuNavEntry(entry.Label, entry.ViewId, entry.Icon)).ToList());
        var actions = ReadMember(
            InstanceContracts.Actions,
            MenuFailure.Actions,
            failures,
            entry => entry is { ActionId: not null, Label: not null },
            () => ((IInstanceActionFlowProvider)plugin).InstanceActionFlows.Select(flow => new ActionFlowEntry(flow.ActionId, flow.Label, flow.RequiredClientCapability)).ToList());
        return new InstanceMenu(views, navigation, actions, failures);
    }

    private static readonly (string Contract, string Member)[] MenuContracts =
    [
        (InstanceContracts.Views, MenuFailure.Views),
        (InstanceContracts.Navigation, MenuFailure.Navigation),
        (InstanceContracts.Actions, MenuFailure.Actions),
    ];

    private bool Has(string contract) => Capabilities.Contracts.Contains(contract);

    private List<T>? ReadMember<T>(string contract, string member, List<MenuFailure> failures, Func<T, bool> isComplete, Func<List<T>> read)
    {
        if (!Has(contract))
        {
            return null;
        }

        try
        {
            var list = read();
            if (!list.All(isComplete))
            {
                throw new InvalidOperationException();
            }

            return list;
        }
        catch (Exception exception)
        {
            failures.Add(new MenuFailure(member, exception.GetType().Name));
            return null;
        }
    }

    public async Task<InstanceMenu> MenuAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await CurrentMenuRead().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw PluginFailures.ToCallException(exception);
        }
    }

    private Task<InstanceMenu> CurrentMenuRead()
    {
        lock (healthGate)
        {
            if (menuRead is null || menuRead.IsCompleted)
            {
                menuRead = PluginCalls.Start(_ => Task.FromResult(ReadMenu()), CancellationToken.None);
            }

            return menuRead;
        }
    }

    private async Task<InstanceMenu> ReadMenuForStartAsync(TimeProvider time, CancellationToken cancellationToken)
    {
        if (!MenuContracts.Any(entry => Has(entry.Contract)))
        {
            return new InstanceMenu(null, null, null, []);
        }

        using var budget = new CancellationTokenSource(PoolDeadlines.Health, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            return await MenuAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new InstanceMenu(
                null,
                null,
                null,
                [.. MenuContracts.Where(entry => Has(entry.Contract)).Select(entry => new MenuFailure(entry.Member, nameof(TimeoutException)))]);
        }
    }

    public async Task<StartInstanceResponse> StartAsync(TimeProvider time, CancellationToken cancellationToken)
    {
        await RunStartAsync(cancellationToken).ConfigureAwait(false);
        var health = await ReadHealthForStartAsync(time, cancellationToken).ConfigureAwait(false);
        var menu = await ReadMenuForStartAsync(time, cancellationToken).ConfigureAwait(false);
        return new StartInstanceResponse(health, menu);
    }

    private async Task RunStartAsync(CancellationToken cancellationToken)
    {
        await PluginCalls.RunAsync(
                async token =>
                {
                    await InOwnerScope(plugin.StartAsync, token).ConfigureAwait(false);
                    Interlocked.CompareExchange(ref lifecycle, Started, NotStarted);
                },
                cancellationToken,
                slot.BeginCall(LifecycleKind.Start))
            .ConfigureAwait(false);
        _ = slot.Live();
    }

    private async Task<PluginHealthReport> ReadHealthForStartAsync(TimeProvider time, CancellationToken cancellationToken)
    {
        var read = CurrentHealthRead();
        try
        {
            return await read.WaitAsync(PoolDeadlines.Health, time, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException) when (!read.IsCompleted)
        {
            return new PluginHealthReport(
                PluginHealthStatus.Unhealthy,
                $"The plugin's health getter did not answer within {PoolDeadlines.Health.TotalSeconds:0} s.",
                time.GetUtcNow());
        }
        catch (Exception exception)
        {
            return new PluginHealthReport(PluginHealthStatus.Unhealthy, PluginFailureText.Describe(exception), time.GetUtcNow());
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        PluginCalls.RunAsync(
            token =>
            {
                Interlocked.CompareExchange(ref lifecycle, StopBegun, Started);
                return InOwnerScope(plugin.StopAsync, token);
            },
            cancellationToken,
            slot.BeginCall(LifecycleKind.Stop));

    private async Task StopIfStartedAsync(TeardownClock clock, ILogger logger, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref lifecycle, StopBegun, Started) != Started)
        {
            return;
        }

        clock.Enter(StopStep);
        using var cancellation = new CancellationTokenSource();
        var running = PluginCalls.Start(token => InOwnerScope(plugin.StopAsync, token), cancellation.Token);
        var waiting = running.WaitAsync(cancellationToken);
        if (!await clock.WaitAsync(waiting).ConfigureAwait(false))
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            LogLateStopOverran(logger, instanceId, clock.Budget);
            await Task.WhenAny(running).ConfigureAwait(false);
            return;
        }

        try
        {
            await waiting.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException && !running.IsCompleted)
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            LogLateStopCutOff(logger, instanceId);
            await Task.WhenAny(running).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogLateStopFailed(logger, exception, instanceId);
        }
    }

    public async Task DisposeAsync(LifecycleCall call, TeardownClock clock, ILogger logger, CancellationToken cancellationToken)
    {
        var teardown = StopAndDisposeAsync(clock, logger, cancellationToken);
        call.Attach(teardown);
        var waiting = teardown.WaitAsync(cancellationToken);
        if (!await clock.WaitAsync(waiting).ConfigureAwait(false))
        {
            _ = PluginCalls.Observed(teardown, exception => LogAbandonedDisposeFailed(logger, exception, instanceId));
            var overran = clock.Overran($"the instance {instanceId:N}");
            LogTeardownOverran(logger, overran.Message);
            throw overran;
        }

        try
        {
            await waiting.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = PluginCalls.Observed(teardown, exception => LogAbandonedDisposeFailed(logger, exception, instanceId));
            throw;
        }
    }

    private async Task StopAndDisposeAsync(TeardownClock clock, ILogger logger, CancellationToken cancellationToken)
    {
        await StopIfStartedAsync(clock, logger, cancellationToken).ConfigureAwait(false);
        await DisposeAndUnloadAsync(clock).ConfigureAwait(false);
    }

    private async Task DisposeAndUnloadAsync(TeardownClock clock)
    {
        try
        {
            clock.Enter(DisposeStep);
            await PluginCalls.RunAsync(_ => InOwnerScope(_ => plugin.DisposeAsync().AsTask(), CancellationToken.None), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await services.DisposeAsync(clock).ConfigureAwait(false);
            }
            finally
            {
                context.Retire();
            }
        }
    }

    public async Task<PluginHealthReport> HealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await CurrentHealthRead().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw PluginFailures.ToCallException(exception);
        }
    }

    public Task ResyncAsync(bool forwarded, CancellationToken cancellationToken)
    {
        var input = Input(InstanceContracts.Input);
        return PluginCalls.RunAsync(token => Marked(forwarded, () => input.TriggerResyncAsync(token)), cancellationToken);
    }

    public Task CommandAsync(RawCommandRequest request, CancellationToken cancellationToken)
    {
        var input = Input(InstanceContracts.Input);
        return PluginCalls.RunCommandAsync(
            token => Marked(request.Forwarded, () => input.SendDeviceCommandAsync(request.DeviceSourceId, request.CommandName, request.PayloadJson, token)),
            cancellationToken);
    }

    public Task TypedCommandAsync(TypedCommandRequest request, CancellationToken cancellationToken)
    {
        var input = Input(InstanceContracts.InputTypedCommands);
        return PluginCalls.RunCommandAsync(
            token => Marked(request.Forwarded, () => input.SendDeviceCommandAsync(request.DeviceSourceId, request.Command, token)),
            cancellationToken);
    }

    public async Task<RedescribeAnswer> RedescribeAsync(RedescribeRequest request, CancellationToken cancellationToken)
    {
        var input = Input(InstanceContracts.InputRedescribe);
        var result = await PluginCalls.RunAsync(token => input.RedescribeDeviceAsync(request.SourceId, request.Options, token).AsTask(), cancellationToken).ConfigureAwait(false);
        return result switch
        {
            RedescribeResult.Described described => new RedescribeAnswer(RedescribeAnswer.Described, described.Devices, described.ReplacesSourceIds, described.Replacements, null),
            RedescribeResult.Unreachable unreachable => new RedescribeAnswer(RedescribeAnswer.Unreachable, null, null, null, unreachable.Reason),
            RedescribeResult.NotOwner => new RedescribeAnswer(RedescribeAnswer.NotOwner, null, null, null, null),
            RedescribeResult.NotSupported notSupported => new RedescribeAnswer(RedescribeAnswer.NotSupported, null, null, null, notSupported.Reason),
            _ => throw new PoolCallException(PluginCallCodes.PluginFailed, $"The plugin answered a redescribe result of an unknown kind {result.GetType().Name}."),
        };
    }

    public Task NotifyAsync(NotifyRequest request, CancellationToken cancellationToken) =>
        PluginCalls.RunAsync(token => Sink().SendNotificationAsync(request.Title, request.Message, request.Level, request.UserId, token), cancellationToken);

    public async Task<TestNotifyResponse> TestNotifyAsync(NotifyRequest request, CancellationToken cancellationToken)
    {
        var sink = Sink();
        var results = await PluginCalls.RunAsync(token => sink.TestNotificationAsync(request.Title, request.Message, request.Level, request.UserId, token), cancellationToken).ConfigureAwait(false);
        return new TestNotifyResponse(results.ToList());
    }

    private static Task Marked(bool forwarded, Func<Task> call) =>
        forwarded ? PoolForwardedCall.RunAsync(call) : call();

    private Task InOwnerScope(Func<CancellationToken, Task> call, CancellationToken cancellationToken)
    {
        using (OAuthRefreshContextRegistry.EnterOwnerScope(instanceId, new ForwardingRefreshContextSink(forwardRefreshContext)))
        {
            return call(cancellationToken);
        }
    }

    private IInputPlugin Input(string contract) =>
        Has(contract) && plugin is IInputPlugin input ? input : throw CapabilityMissing();

    private INotificationSink Sink() =>
        Has(InstanceContracts.NotificationSink) && plugin is INotificationSink sink ? sink : throw CapabilityMissing();

    private PoolCallException CapabilityMissing() =>
        new(PluginCallCodes.CapabilityMissing, $"The instance {instanceId:N} does not have the capability this call needs.");

    private Task<PluginHealthReport> CurrentHealthRead()
    {
        lock (healthGate)
        {
            if (healthRead is null || healthRead.IsCompleted)
            {
                healthRead = PluginCalls.Start(_ => Task.FromResult(plugin.GetHealth()), CancellationToken.None);
            }

            return healthRead;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Text}")]
    private static partial void LogTeardownOverran(ILogger logger, string text);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The StopAsync of the instance {InstanceId} before its dispose did not return within the teardown budget of {Budget}; the dispose waits for it.")]
    private static partial void LogLateStopOverran(ILogger logger, Guid instanceId, TimeSpan budget);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The StopAsync of the instance {InstanceId} before its dispose was cut off by the cancellation of the dispose call; the dispose waits for it.")]
    private static partial void LogLateStopCutOff(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disposing the instance {InstanceId} failed after its dispose call was abandoned.")]
    private static partial void LogAbandonedDisposeFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The StopAsync of the instance {InstanceId} before its dispose failed.")]
    private static partial void LogLateStopFailed(ILogger logger, Exception exception, Guid instanceId);
}
