using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Authorization;
using Reeve.Application.Common;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.PluginAbstractions.Views;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginViewService(
    IPluginInstanceManager pluginInstanceManager,
    IAuthorizationService authorizationService,
    IOptions<PluginsOptions> pluginsOptions,
    ILogger<PluginViewService> logger,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    public async Task<PluginViewResponse?> BuildAsync(
        Guid actorUserId,
        Guid instanceId,
        string viewId,
        CancellationToken cancellationToken)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var plugin = pluginInstanceManager.GetPlugin(instanceId);
        if (PluginCapabilities.Of<IPluginViewProvider>(plugin) is not { } viewProvider)
        {
            return null;
        }

        var content = await BuildViewContentAsync(viewProvider, instanceId, viewId, cancellationToken);
        if (content is null)
        {
            return null;
        }

        var label = viewProvider.Views
            .FirstOrDefault(v => string.Equals(v.ViewId, viewId, StringComparison.Ordinal))?.Label;

        return new PluginViewResponse(
            InstanceId: instanceId,
            ViewId: viewId,
            Label: label,
            Content: new PluginViewContentDto(content.ComponentKind, content.Payload));
    }

    private async Task<PluginViewContent?> BuildViewContentAsync(
        IPluginViewProvider plugin,
        Guid instanceId,
        string viewId,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = pluginsOptions.Value.Diagnostics.CollectTimeoutSeconds;
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), time);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var buildTask = plugin.BuildViewAsync(viewId, linkedCts.Token);
            var delayTask = Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), time, cancellationToken);
            var winner = await Task.WhenAny(buildTask, delayTask);
            if (winner == delayTask)
            {
                logger.LogWarning(
                    "Plugin instance {InstanceId}: IPluginViewProvider.BuildViewAsync({ViewId}) exceeded the {Timeout}s budget; dropping view.",
                    instanceId, LogValue.Safe(viewId), timeoutSeconds);
                return null;
            }
            return await buildTask;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Plugin instance {InstanceId}: IPluginViewProvider.BuildViewAsync({ViewId}) threw {ExceptionType}; dropping view.",
                instanceId, LogValue.Safe(viewId), ex.GetType().Name);
            return null;
        }
    }
}
