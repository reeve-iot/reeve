using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Scenes;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed partial class MatterBridgeSceneActivation(
    MatterBridgeOptions options,
    IPluginHostServices hostServices,
    IServiceScopeFactory scopeFactory,
    IClusterGenerations generations,
    IClusterScopeAccessor scopes,
    Action ensureOwner,
    MatterBridgeLinkSender sender,
    CancellationTokenSource linkStop,
    ILogger logger)
{
    internal async Task OnSceneActivateFrameAsync(SessionEnvelope envelope)
    {
        if (MatterBridgeSessionFrames.TryReadSceneActivate(envelope) is { IsSuccess: true, Payload: { } activate })
        {
            await HandleSceneActivateAsync(activate).ConfigureAwait(false);
        }
    }

    private void RequireSceneControlGrant()
    {
        if (hostServices.TryGet<ISceneControlAccess>() is null)
            throw new InvalidOperationException("Matter bridge requires the 'scenes.control' capability.");
    }

    private bool IsSceneExported(Guid sceneId)
    {
        using (scopes.BeginBackground())
        {
            return generations.TryPin()?.Get<MatterBridgeState>(MatterBridgeReconciler.Type).ExportedScenes.ContainsKey(sceneId) ?? false;
        }
    }

    private async Task HandleSceneActivateAsync(MatterBridgeSceneActivate activate)
    {
        var sw = Stopwatch.StartNew();
        MatterBridgeCommandResponse? response;

        if (!Guid.TryParse(activate.SceneId, out var sceneId))
        {
            response = MatterBridgeProjection.ToErrorResponse(
                activate.CorrelationId, MatterBridgeProjection.NotVisibleReason, $"Invalid sceneId '{activate.SceneId}'.", sw.Elapsed.TotalMilliseconds);
        }
        else
        {
            response = await ActivateAsync(activate, sceneId, sw).ConfigureAwait(false);
            if (response is null) return;
        }

        await sender.SendCommandAsync(
            MatterBridgeCommandKinds.SceneResponse,
            MatterBridgeSessionFrames.CreateSceneResponseCommand(response, Guid.NewGuid()),
            response, linkStop.Token).ConfigureAwait(false);
    }

    private async Task<MatterBridgeCommandResponse?> ActivateAsync(MatterBridgeSceneActivate activate, Guid sceneId, Stopwatch sw)
    {
        try
        {
            if (!IsSceneExported(sceneId))
            {
                return MatterBridgeProjection.ToErrorResponse(
                    activate.CorrelationId, MatterBridgeProjection.NotVisibleReason, $"Scene '{activate.SceneId}' is not exported to the bridge.", sw.Elapsed.TotalMilliseconds);
            }

            try
            {
                ensureOwner();
            }
            catch (OwnershipLostException)
            {
                LogSceneActivationDroppedLinkLost(logger, activate.SceneId);
                return null;
            }

            RequireSceneControlGrant();
            using var scope = scopeFactory.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<ISceneService>()
                .ActivateSceneAsync(options.BridgeIdentityId!.Value, sceneId, linkStop.Token)
                .ConfigureAwait(false);
            if (result is { DispatchedActionCount: 0, SkippedActions.Count: > 0 })
            {
                logger.LogWarning("Matter bridge activation of scene {SceneId} reached no device: {Reason}",
                    sceneId, SceneNotDeliveredException.Describe(sceneId, result.SkippedActions));
            }
            return new MatterBridgeCommandResponse(activate.CorrelationId, Success: true, Status: "Accepted", DurationMs: sw.Elapsed.TotalMilliseconds);
        }
        catch (SceneAccessDeniedException ex)
        {
            logger.LogWarning(
                "Matter bridge activation of scene {SceneId} was refused: the bridge identity may not access the scene.",
                sceneId);
            return MatterBridgeProjection.ToErrorResponse(
                activate.CorrelationId, "Rejected", ex.Message, sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            return MatterBridgeProjection.ToErrorResponse(
                activate.CorrelationId, "Rejected", ex.Message, sw.Elapsed.TotalMilliseconds);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Matter bridge dropped the activation of scene {SceneId}: this replica no longer holds the link.")]
    private static partial void LogSceneActivationDroppedLinkLost(ILogger logger, string sceneId);
}
