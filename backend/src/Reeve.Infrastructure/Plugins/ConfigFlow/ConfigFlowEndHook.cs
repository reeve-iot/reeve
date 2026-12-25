using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.Plugins.ConfigFlow;

public sealed class ConfigFlowEndHook(
    IPluginFlows flows,
    IInstalledPluginTypeResolver typeResolver,
    IHostApplicationLifetime lifetime,
    IOptions<ConfigFlowOptions> options,
    TimeProvider time,
    ILogger<ConfigFlowEndHook> logger)
{
    private readonly TimeSpan hookBound = TimeSpan.FromMilliseconds(options.Value.EndHookTimeoutMs);
    private readonly ConcurrentDictionary<Task, byte> inFlight = new();

    public void Tell(ConfigFlowState flow, ConfigFlowEndReason reason)
    {
        var work = RunDetached(() => TellAsync(flow, reason));
        inFlight[work] = 0;
        _ = work.ContinueWith(t => inFlight.TryRemove(t, out _), TaskScheduler.Default);
    }

    internal async Task WhenIdleAsync()
    {
        while (!inFlight.IsEmpty)
        {
            await Task.WhenAll(inFlight.Keys).ConfigureAwait(false);
            await Task.Yield();
        }
    }

    private async Task TellAsync(ConfigFlowState flow, ConfigFlowEndReason reason)
    {
        var stopping = lifetime.ApplicationStopping;
        if (stopping.IsCancellationRequested)
        {
            return;
        }

        using var bound = new CancellationTokenSource(hookBound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, bound.Token);
        try
        {
            var work = RunDetached(() => RunHookAsync(flow, reason, linked.Token));
            var winner = await Task.WhenAny(work, Task.Delay(hookBound, time, linked.Token));
            if (winner != work)
            {
                await linked.CancelAsync();
                if (!stopping.IsCancellationRequested)
                {
                    logger.LogWarning("The end-of-flow hook of flow {FlowId} ({Reason}) did not return within {TimeoutMs}ms; not waiting for it.",
                        flow.FlowId, reason, hookBound.TotalMilliseconds);
                }

                _ = work.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                return;
            }

            await work;
        }
        catch (Exception ex)
        {
            logger.LogWarning("The end-of-flow hook of flow {FlowId} ({Reason}) failed. Type: {ExceptionType}.",
                flow.FlowId, reason, ex.GetType().Name);
        }
    }

    private static Task RunDetached(Func<Task> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work);
        }
    }

    private async Task RunHookAsync(ConfigFlowState flow, ConfigFlowEndReason reason, CancellationToken ct)
    {
        if (flow.IsActionFlow)
        {
            if (flow.ActionFlowInstanceId is { } instanceId && flow.ActionId is { } actionId)
            {
                await flows.ActionEndedAsync(instanceId, actionId, flow.FlowId, reason, ct);
            }

            return;
        }

        if (await ResolveFactoryAsync(flow.PluginTypeId, ct) is { } factory)
        {
            await flows.ConfigEndedAsync(flow.PluginTypeId, factory, flow.FlowId, flow.PendingPluginInstanceId ?? Guid.NewGuid(), reason, ct);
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
}
