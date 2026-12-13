using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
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
    PluginRegistry registry,
    TimeProvider timeProvider,
    ILogger<PooledPluginFlows> logger)
{
    internal const string RestartedMessage = "The plugin's process restarted. Submit this step again.";

    internal const string HostChangedMessage = "The plugin's pool is now hosted by another replica, so this flow ended. Start it again.";

    public Task<FlowAnswer<ConfigFlowStep>> ConfigStartAsync(
        PooledPluginFactory type, Guid subjectId, CancellationToken cancellationToken) =>
        RunAsync(
            type,
            type.ScopeRequest(subjectId, DenyAllHostServices.Instance),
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
                        PoolWork.Flow).ConfigureAwait(false);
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
        PooledPluginFactory type,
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
            type,
            type.ScopeRequest(subjectId, context.HostServices),
            deadline,
            RetryAnswer,
            (scope, token) => SubmitCallAsync(scope, FlowTargets.ConfigSubmit, request, PoolPluginJson.Default.ConfigSubmitRequest, deadline, instanceKeyed: false, token),
            cancellationToken,
            onNamedRefusal: RefusedAnswer);
    }

    public Task ConfigEndedAsync(
        PooledPluginFactory type,
        string flowId,
        ConfigFlowEndReason reason,
        CancellationToken cancellationToken) =>
        RunAsync(
            type,
            type.ScopeRequest(Guid.NewGuid(), DenyAllHostServices.Instance),
            PoolDeadlines.Call,
            null,
            (scope, token) => EndedCallAsync(
                scope,
                FlowTargets.ConfigEnded,
                new FlowEndedRequest(flowId, FlowWireMapping.ToWire(reason)),
                PoolPluginJson.Default.FlowEndedRequest,
                token),
            cancellationToken);

    public Task<FlowAnswer<ConfigFlowStep>> RepairStartAsync(
        Guid instanceId, PooledPluginFactory type, string repairFlowId, CancellationToken cancellationToken) =>
        RunAsync(
            type,
            type.ScopeRequest(instanceId, DenyAllHostServices.Instance),
            PoolDeadlines.Call,
            null,
            async (scope, token) =>
            {
                try
                {
                    var answer = await scope.CallAsync(
                        FlowTargets.RepairStart,
                        new RepairStartRequest(repairFlowId),
                        PoolPluginJson.Default.RepairStartRequest,
                        PoolPluginJson.Default.FlowStepAnswer,
                        PoolDeadlines.Call,
                        token,
                        PoolWork.Flow).ConfigureAwait(false);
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
        PooledPluginFactory type,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        RepairFlowContext context,
        TimeSpan bound,
        CancellationToken cancellationToken)
    {
        var request = new RepairSubmitRequest(context.RepairFlowId, stepId, FlowWireMapping.Answers(answers), FlowWireMapping.ToWire(context));
        var deadline = PooledDeadlines.Over(bound);
        return RunAsync(
            type,
            type.ScopeRequest(context.PluginInstanceId, context.HostServices),
            deadline,
            RetryAnswer,
            (scope, token) => SubmitCallAsync(scope, FlowTargets.RepairSubmit, request, PoolPluginJson.Default.RepairSubmitRequest, deadline, instanceKeyed: false, token),
            cancellationToken,
            onNamedRefusal: RefusedAnswer);
    }

    public IReadOnlyList<ActionEntry> Actions(Guid instanceId)
    {
        if (instances.GetLoadedOrRemotePlugin(instanceId) is not PooledInstance plugin || plugin.Menu.Read().Actions is not { } actions)
        {
            return [];
        }

        return actions.Select(action => new ActionEntry(PoolCallLimits.CutMessage(action.ActionId), PoolCallLimits.CutMessage(action.Label), PoolCallLimits.CutMessage(action.RequiredClientCapability))).ToArray();
    }

    public async Task<FlowAnswer<ConfigFlowStep>> ActionStartAsync(Guid instanceId, string actionId, CancellationToken cancellationToken)
    {
        if (instances.GetPlugin(instanceId) is not PooledInstance plugin)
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
        catch (PooledPluginCallException exception) when (PoolForwardCodes.RanNothing(exception.Code))
        {
            throw new PluginInstanceForwardRefusedException(exception.Code, exception.Message);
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
        if (instances.GetPlugin(context.PluginInstanceId) is not PooledInstance)
        {
            return Task.FromResult(FlowAnswer<ConfigFlowResult>.Missing(FlowLookup.NotRunning));
        }

        if (registry.Find(pluginTypeId) is not PooledPluginFactory type)
        {
            throw new InvalidOperationException($"The plugin type '{pluginTypeId}' has no pooled factory in the registry.");
        }

        var request = new ActionSubmitRequest(
            context.PluginInstanceId, context.ActionId, stepId, FlowWireMapping.Answers(answers), FlowWireMapping.ToWire(context));
        var deadline = PooledDeadlines.Over(bound);
        return RunAsync(
            type,
            type.ScopeRequest(context.PluginInstanceId, context.HostServices),
            deadline,
            RetryAnswer,
            (scope, token) => SubmitCallAsync(scope, FlowTargets.ActionSubmit, request, PoolPluginJson.Default.ActionSubmitRequest, deadline, instanceKeyed: true, token),
            cancellationToken,
            onNamedRefusal: RefusedAnswer);
    }

    public async Task ActionEndedAsync(
        Guid instanceId, string actionId, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
    {
        if (instances.GetPlugin(instanceId) is not PooledInstance plugin || !plugin.Has(InstanceContracts.Actions))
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

    private static FlowAnswer<ConfigFlowResult> RefusedAnswer(PooledPluginCallException refusal) =>
        FlowAnswer<ConfigFlowResult>.Found(
            refusal.NamesOtherHost
                ? new ConfigFlowResult.Error(HostChangedMessage)
                : new ConfigFlowResult.Retry(refusal.Message));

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
        TimeSpan deadline,
        bool instanceKeyed,
        CancellationToken cancellationToken)
    {
        try
        {
            var answer = await scope.CallAsync(
                target, request, requestInfo, PoolPluginJson.Default.FlowResultWire, deadline, cancellationToken, PoolWork.Flow).ConfigureAwait(false);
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
        CancellationToken cancellationToken)
    {
        try
        {
            await scope.CallAsync(
                target, request, requestInfo, PoolProtocolJson.Default.PoolEmpty, PoolDeadlines.Call, cancellationToken, PoolWork.Flow).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (LookupOf(exception, instanceKeyed: true) is not null)
        {
        }

        return true;
    }

    private async Task<TResult> RunAsync<TResult>(
        PooledPluginFactory type,
        PooledScopeRequest request,
        TimeSpan deadline,
        Func<TResult>? onLoss,
        Func<PooledScope, CancellationToken, Task<TResult>> call,
        CancellationToken cancellationToken,
        Func<PooledPluginCallException, TResult>? onNamedRefusal = null)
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
            return LostOrThrow(type, onLoss);
        }
        catch (PooledPluginCallException exception) when (PooledCallFailures.MetNoPoolAtOpen(exception))
        {
            return LostOrThrow(type, onLoss);
        }
        catch (PooledPluginCallException exception) when (onLoss is not null && exception.Code == PoolCallCodes.SessionEnded)
        {
            return onLoss();
        }
        catch (PooledPluginCallException exception) when (onNamedRefusal is not null && (exception.Code == PooledCallFailures.EgressProxyNotConfigured || PooledCallFailures.IsNotPoolHost(exception)))
        {
            return onNamedRefusal(exception);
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
            throw new TimeoutException($"The pool '{type.AssignedPool}' did not answer the flow call within its deadline.");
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

    private static TResult LostOrThrow<TResult>(PooledPluginFactory type, Func<TResult>? onLoss) =>
        onLoss is null ? throw type.Failures.PoolNotRunning(type.AssignedPool, type.PluginTypeId) : onLoss();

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
