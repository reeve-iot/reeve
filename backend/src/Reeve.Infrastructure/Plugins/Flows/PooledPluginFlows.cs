using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Flows;

internal sealed partial class PooledPluginFlows(
    IPooledScopes scopes,
    IPluginInstanceManager instances,
    IPluginAssemblyPaths assemblyPaths,
    TimeProvider timeProvider,
    ILogger<PooledPluginFlows> logger)
{
    internal const string RestartedMessage = "The plugin's process restarted. Submit this step again.";

    public Task<FlowAnswer<ConfigFlowStep>> ConfigStartAsync(
        string pluginTypeId, string assemblyPath, Guid subjectId, CancellationToken cancellationToken) =>
        RunAsync(
            new PooledScopeRequest(pluginTypeId, assemblyPath, subjectId, DenyAllHostServices.Instance),
            PoolDeadlines.Call,
            null,
            async (scope, token) =>
            {
                try
                {
                    var answer = await scope.CallAsync(
                        FlowTargets.ConfigStart,
                        new PoolEmpty(),
                        PoolProtocolJson.Default.PoolEmpty,
                        PoolPluginJson.Default.FlowStepAnswer,
                        PoolDeadlines.Call,
                        token,
                        FlowOwner(pluginTypeId)).ConfigureAwait(false);
                    return answer.Step is { } step
                        ? FlowAnswer<ConfigFlowStep>.Found(FlowWireMapping.ToSdk(step))
                        : FlowAnswer<ConfigFlowStep>.Missing(FlowLookup.NoStartStep);
                }
                catch (PooledPluginCallException exception) when (LookupOf(exception, instanceKeyed: false) is { } lookup)
                {
                    return FlowAnswer<ConfigFlowStep>.Missing(lookup);
                }
            },
            cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> ConfigSubmitAsync(
        string pluginTypeId,
        string assemblyPath,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        Guid subjectId,
        TimeSpan bound,
        CancellationToken cancellationToken)
    {
        var request = new ConfigSubmitRequest(stepId, FlowWireMapping.Answers(answers), FlowWireMapping.ToWire(context));
        var deadline = PooledDeadlines.Over(bound);
        return RunAsync(
            new PooledScopeRequest(pluginTypeId, assemblyPath, subjectId, context.HostServices),
            deadline,
            RetryAnswer,
            (scope, token) => SubmitCallAsync(scope, FlowTargets.ConfigSubmit, request, PoolPluginJson.Default.ConfigSubmitRequest, pluginTypeId, deadline, instanceKeyed: false, token),
            cancellationToken);
    }

    public Task ConfigEndedAsync(
        string pluginTypeId,
        string assemblyPath,
        string flowId,
        ConfigFlowEndReason reason,
        CancellationToken cancellationToken) =>
        RunAsync(
            new PooledScopeRequest(pluginTypeId, assemblyPath, Guid.NewGuid(), DenyAllHostServices.Instance),
            PoolDeadlines.Call,
            null,
            (scope, token) => EndedCallAsync(
                scope,
                FlowTargets.ConfigEnded,
                new FlowEndedRequest(flowId, FlowWireMapping.ToWire(reason)),
                PoolPluginJson.Default.FlowEndedRequest,
                pluginTypeId,
                token),
            cancellationToken);

    public Task<FlowAnswer<ConfigFlowStep>> RepairStartAsync(
        Guid instanceId, string pluginTypeId, string assemblyPath, string repairFlowId, CancellationToken cancellationToken) =>
        RunAsync(
            new PooledScopeRequest(pluginTypeId, assemblyPath, instanceId, DenyAllHostServices.Instance),
            PoolDeadlines.Call,
            null,
            async (scope, token) =>
            {
                try
                {
                    var answer = await scope.CallAsync(
                        FlowTargets.RepairStart,
                        new RepairStartRequest(repairFlowId, instanceId),
                        PoolPluginJson.Default.RepairStartRequest,
                        PoolPluginJson.Default.FlowStepAnswer,
                        PoolDeadlines.Call,
                        token,
                        FlowOwner(pluginTypeId)).ConfigureAwait(false);
                    return FlowAnswer<ConfigFlowStep>.Found(
                        FlowWireMapping.ToSdk(answer.Step ?? throw PooledCallFailures.Malformed("The repair start answer has no step.")));
                }
                catch (PooledPluginCallException exception) when (LookupOf(exception, instanceKeyed: false) is { } lookup)
                {
                    return FlowAnswer<ConfigFlowStep>.Missing(lookup);
                }
            },
            cancellationToken);

    public Task<FlowAnswer<ConfigFlowResult>> RepairSubmitAsync(
        string pluginTypeId,
        string assemblyPath,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        RepairFlowContext context,
        TimeSpan bound,
        CancellationToken cancellationToken)
    {
        var request = new RepairSubmitRequest(context.RepairFlowId, stepId, FlowWireMapping.Answers(answers), FlowWireMapping.ToWire(context));
        var deadline = PooledDeadlines.Over(bound);
        return RunAsync(
            new PooledScopeRequest(pluginTypeId, assemblyPath, context.PluginInstanceId, context.HostServices),
            deadline,
            RetryAnswer,
            (scope, token) => SubmitCallAsync(scope, FlowTargets.RepairSubmit, request, PoolPluginJson.Default.RepairSubmitRequest, pluginTypeId, deadline, instanceKeyed: false, token),
            cancellationToken);
    }

    public IReadOnlyList<ActionEntry> Actions(Guid instanceId)
    {
        if (instances.GetLoadedPlugin(instanceId) is not PooledPlugin plugin || plugin.Menu.Read().Actions is not { } actions)
        {
            return [];
        }

        return actions.Select(action => new ActionEntry(PoolCallLimits.CutMessage(action.ActionId), PoolCallLimits.CutMessage(action.Label), PoolCallLimits.CutMessage(action.RequiredClientCapability))).ToArray();
    }

    public async Task<FlowAnswer<ConfigFlowStep>> ActionStartAsync(Guid instanceId, string actionId, CancellationToken cancellationToken)
    {
        if (instances.GetPlugin(instanceId) is not PooledPlugin plugin)
        {
            return FlowAnswer<ConfigFlowStep>.Missing(FlowLookup.NotRunning);
        }

        if (!plugin.Has(InstanceContracts.Actions))
        {
            return FlowAnswer<ConfigFlowStep>.Missing(FlowLookup.NoFlows);
        }

        try
        {
            var answer = await plugin.CallAsync(
                FlowTargets.ActionStart,
                new ActionStartRequest(instanceId, actionId),
                PoolPluginJson.Default.ActionStartRequest,
                PoolPluginJson.Default.FlowStepAnswer,
                PoolDeadlines.Call,
                cancellationToken).ConfigureAwait(false);
            return FlowAnswer<ConfigFlowStep>.Found(
                FlowWireMapping.ToSdk(answer.Step ?? throw PooledCallFailures.Malformed("The action start answer has no step.")));
        }
        catch (PooledPluginCallException exception) when (LookupOf(exception, instanceKeyed: true) is { } lookup)
        {
            return FlowAnswer<ConfigFlowStep>.Missing(lookup);
        }
    }

    public Task<FlowAnswer<ConfigFlowResult>> ActionSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        TimeSpan bound,
        CancellationToken cancellationToken)
    {
        if (instances.GetPlugin(context.PluginInstanceId) is not PooledPlugin)
        {
            return Task.FromResult(FlowAnswer<ConfigFlowResult>.Missing(FlowLookup.NotRunning));
        }

        if (assemblyPaths.Resolve(pluginTypeId) is not PluginAssemblyPathSelection.Resolved resolved)
        {
            throw new InvalidOperationException($"The installed assembly of the plugin type '{pluginTypeId}' does not resolve.");
        }

        var request = new ActionSubmitRequest(
            context.PluginInstanceId, context.ActionId, stepId, FlowWireMapping.Answers(answers), FlowWireMapping.ToWire(context));
        var deadline = PooledDeadlines.Over(bound);
        return RunAsync(
            new PooledScopeRequest(pluginTypeId, resolved.Path, context.PluginInstanceId, context.HostServices),
            deadline,
            RetryAnswer,
            (scope, token) => SubmitCallAsync(scope, FlowTargets.ActionSubmit, request, PoolPluginJson.Default.ActionSubmitRequest, pluginTypeId, deadline, instanceKeyed: true, token),
            cancellationToken);
    }

    public async Task ActionEndedAsync(
        Guid instanceId, string actionId, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
    {
        if (instances.GetPlugin(instanceId) is not PooledPlugin plugin || !plugin.Has(InstanceContracts.Actions))
        {
            return;
        }

        try
        {
            await plugin.CallAsync(
                FlowTargets.ActionEnded,
                new ActionEndedRequest(instanceId, actionId, flowId, FlowWireMapping.ToWire(reason)),
                PoolPluginJson.Default.ActionEndedRequest,
                PoolProtocolJson.Default.PoolEmpty,
                PoolDeadlines.Call,
                cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (LookupOf(exception, instanceKeyed: true) is not null)
        {
        }
    }

    private static FlowAnswer<ConfigFlowResult> RetryAnswer() =>
        FlowAnswer<ConfigFlowResult>.Found(new ConfigFlowResult.Retry(RestartedMessage));

    private static string FlowOwner(string pluginTypeId) => PoolOwners.TypeWork(pluginTypeId, "flow");

    private static FlowLookup? LookupOf(PooledPluginCallException exception, bool instanceKeyed) =>
        exception.Code switch
        {
            PluginCallCodes.CapabilityMissing => FlowLookup.NoFlows,
            PluginCallCodes.FlowUnknown => FlowLookup.UnknownFlow,
            PluginCallCodes.InstanceUnknown when instanceKeyed => FlowLookup.NotRunning,
            _ => null,
        };

    private static async Task<FlowAnswer<ConfigFlowResult>> SubmitCallAsync<TRequest>(
        PooledScope scope,
        string target,
        TRequest request,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> requestInfo,
        string pluginTypeId,
        TimeSpan deadline,
        bool instanceKeyed,
        CancellationToken cancellationToken)
    {
        try
        {
            var answer = await scope.CallAsync(
                target, request, requestInfo, PoolPluginJson.Default.FlowResultWire, deadline, cancellationToken, FlowOwner(pluginTypeId)).ConfigureAwait(false);
            return FlowAnswer<ConfigFlowResult>.Found(FlowWireMapping.ToSdk(answer));
        }
        catch (PooledPluginCallException exception) when (LookupOf(exception, instanceKeyed) is { } lookup)
        {
            return FlowAnswer<ConfigFlowResult>.Missing(lookup);
        }
    }

    private static async Task<bool> EndedCallAsync<TRequest>(
        PooledScope scope,
        string target,
        TRequest request,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> requestInfo,
        string pluginTypeId,
        CancellationToken cancellationToken)
    {
        try
        {
            await scope.CallAsync(
                target, request, requestInfo, PoolProtocolJson.Default.PoolEmpty, PoolDeadlines.Call, cancellationToken, FlowOwner(pluginTypeId)).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (LookupOf(exception, instanceKeyed: true) is not null)
        {
        }

        return true;
    }

    private async Task<TResult> RunAsync<TResult>(
        PooledScopeRequest request,
        TimeSpan deadline,
        Func<TResult>? onLoss,
        Func<PooledScope, CancellationToken, Task<TResult>> call,
        CancellationToken cancellationToken)
    {
        using var expiry = new CancellationTokenSource(deadline, timeProvider);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        PooledScope scope;
        try
        {
            scope = await scopes.OpenAsync(request, bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && expiry.IsCancellationRequested)
        {
            return onLoss is null ? throw PooledCallFailures.PoolNotRunning() : onLoss();
        }
        catch (PooledPluginCallException exception) when (onLoss is not null && exception.Code == PoolCallCodes.SessionEnded)
        {
            return onLoss();
        }

        var answered = false;
        try
        {
            var result = await call(scope, bounded.Token).ConfigureAwait(false);
            answered = true;
            return result;
        }
        catch (PooledPluginCallException exception) when (onLoss is not null && exception.Code == PoolCallCodes.SessionEnded)
        {
            return onLoss();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && expiry.IsCancellationRequested)
        {
            throw new TimeoutException("The pool did not answer the flow call within its deadline.");
        }
        finally
        {
            if (answered)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _ = CloseInBackgroundAsync(scope);
            }
        }
    }

    private async Task CloseInBackgroundAsync(PooledScope scope)
    {
        try
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogCloseFailed(logger, exception.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A flow scope could not be closed: {ExceptionType}.")]
    private static partial void LogCloseFailed(ILogger logger, string exceptionType);
}
