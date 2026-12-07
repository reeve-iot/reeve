using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Plugins.ConfigFlow;

public sealed partial class ConfigFlowEndHookRunner(
    IConnectionMultiplexer redis,
    IReplicaRequestRelay relay,
    IPluginFlows flows,
    IInstalledPluginTypeResolver typeResolver,
    IHostApplicationLifetime lifetime,
    IOptions<ConfigFlowOptions> options,
    TimeProvider time,
    ILogger<ConfigFlowEndHookRunner> logger) : IConfigFlowEndNotifier
{
    private readonly ConfigFlowOptions opts = options.Value;
    private readonly ConcurrentDictionary<Task, byte> inFlight = new();

    internal static string HookInvokedKey(string flowId) => $"configflow:hookinvoked:{flowId}";

    private TimeSpan HookBound => TimeSpan.FromMilliseconds(opts.EndHookTimeoutMs);

    public void Deliver(ConfigFlowEndTarget target, ConfigFlowEndReason reason, ReplicaProcess? owner)
    {
        var work = RunDetached(() => DeliverAsync(target, reason, owner));
        inFlight[work] = 0;
        _ = work.ContinueWith(t => inFlight.TryRemove(t, out _), TaskScheduler.Default);
    }

    private static Task RunDetached(Func<Task> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work);
        }
    }

    internal async Task WhenIdleAsync()
    {
        while (!inFlight.IsEmpty)
        {
            await Task.WhenAll(inFlight.Keys).ConfigureAwait(false);
            await Task.Yield();
        }
    }

    public Task RunHereAsync(ConfigFlowEndTarget target, ConfigFlowEndReason reason, CancellationToken ct) =>
        CallHereAsync(target, reason, ct);

    private async Task DeliverAsync(ConfigFlowEndTarget target, ConfigFlowEndReason reason, ReplicaProcess? owner)
    {
        try
        {
            var stopping = lifetime.ApplicationStopping;
            if (owner is not null && owner != relay.Local && !await TrySendToOwnerAsync(target, reason, owner, stopping))
            {
                return;
            }

            await CallHereAsync(target, reason, stopping);
        }
        catch (Exception ex)
        {
            logger.LogWarning("The end-of-flow notice of flow {FlowId} ({Reason}) failed. Type: {ExceptionType}.",
                target.FlowId, reason, ex.GetType().Name);
        }
    }

    private async Task<bool> TrySendToOwnerAsync(
        ConfigFlowEndTarget target, ConfigFlowEndReason reason, ReplicaProcess owner, CancellationToken stopping)
    {
        using var ceiling = new CancellationTokenSource(HookBound + relay.SendOverhead, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, ceiling.Token);
        try
        {
            var outcome = await relay.SendAsync(
                owner, ConfigFlowEndRelay.Kind, ConfigFlowEndRelay.Write(target, reason), HookBound, linked.Token);
            if (outcome is ReplicaRelayOutcome.Answered { Reply: ConfigFlowEndRelay.Done })
            {
                return false;
            }

            if (outcome is ReplicaRelayOutcome.Answered)
            {
                LogFlowOwnerFencedLeftEnd(logger, target.FlowId, owner.ReplicaId);
            }
            else
            {
                LogFlowOwnerDidNotAnswer(logger, target.FlowId, owner.ReplicaId, outcome.GetType().Name);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Flow {FlowId}: its end could not be sent to owner {ReplicaId}; telling the plugin here. Type: {ExceptionType}.",
                target.FlowId, owner.ReplicaId, ex.GetType().Name);
        }

        return true;
    }

    private async Task CallHereAsync(ConfigFlowEndTarget target, ConfigFlowEndReason reason, CancellationToken outer)
    {
        if (outer.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return;
        }

        try
        {
            var invoking = await redis.GetDatabase().StringSetAsync(
                HookInvokedKey(target.FlowId), relay.Local.ReplicaId, opts.EndClaimTtl(), false, When.NotExists, CommandFlags.None);
            if (!invoking)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("Flow {FlowId}: the call claim for its end hook could not be taken, so the plugin is not told. Type: {ExceptionType}.",
                target.FlowId, ex.GetType().Name);
            return;
        }

        using var bound = new CancellationTokenSource(HookBound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outer, lifetime.ApplicationStopping, bound.Token);
        try
        {
            var work = RunDetached(() => RunHookAsync(target, reason, linked.Token));
            var winner = await Task.WhenAny(work, Task.Delay(HookBound, time, linked.Token));
            if (winner != work)
            {
                await linked.CancelAsync();
                if (!outer.IsCancellationRequested && !lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    logger.LogWarning("The end-of-flow hook of flow {FlowId} ({Reason}) did not return within {TimeoutMs}ms; not waiting for it.",
                        target.FlowId, reason, opts.EndHookTimeoutMs);
                }

                _ = work.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                return;
            }

            await work;
        }
        catch (Exception ex)
        {
            logger.LogWarning("The end-of-flow hook of flow {FlowId} ({Reason}) failed. Type: {ExceptionType}.",
                target.FlowId, reason, ex.GetType().Name);
        }
    }

    private async Task RunHookAsync(ConfigFlowEndTarget target, ConfigFlowEndReason reason, CancellationToken ct)
    {
        if (target.IsActionFlow)
        {
            if (target.ActionInstanceId is { } instanceId && target.ActionId is { } actionId)
            {
                await flows.ActionEndedAsync(instanceId, actionId, target.FlowId, reason, ct);
            }

            return;
        }

        if (target.PluginTypeId.Length != 0 && await ResolveFactoryAsync(target.PluginTypeId, ct) is { } factory)
        {
            await flows.ConfigEndedAsync(target.PluginTypeId, factory, target.FlowId, reason, ct);
        }
    }

    private async Task<IPluginFactory?> ResolveFactoryAsync(string pluginTypeId, CancellationToken ct)
    {
        try
        {
            return await typeResolver.ResolveAsync(pluginTypeId, ct).ConfigureAwait(false);
        }
        catch (PluginTypeNotRunnableHereException)
        {
            return null;
        }
        catch (PluginTypeNotFoundException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Flow {FlowId}: its owner {ReplicaId} is fenced and left its end to this replica; telling the plugin here.")]
    private static partial void LogFlowOwnerFencedLeftEnd(ILogger logger, string flowId, string replicaId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Flow {FlowId}: its owner {ReplicaId} did not answer its end ({Outcome}); telling the plugin here, unless the owner already did.")]
    private static partial void LogFlowOwnerDidNotAnswer(ILogger logger, string flowId, string replicaId, string outcome);
}
