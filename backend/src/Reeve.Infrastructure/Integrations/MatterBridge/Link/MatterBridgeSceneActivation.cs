using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Application.Scenes;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeSceneActivation(
    MatterBridgeOptions options,
    IPluginHostServices hostServices,
    IServiceScopeFactory scopeFactory,
    IConfigView<MatterBridgeState> bridge,
    MatterBridgeLinkSender sender,
    Func<TimeProvider> time,
    ILogger logger)
{
    internal Task RefuseAsync(MatterBridgeSceneActivate activate, string errorCode, string message) =>
        SendResponseAsync(MatterBridgeProjection.ToErrorResponse(activate.CorrelationId, errorCode, message, durationMs: null));

    private void RequireSceneControlGrant()
    {
        if (hostServices.TryGet<ISceneControlAccess>() is null)
            throw new InvalidOperationException("Matter bridge requires the 'scenes.control' capability.");
    }

    private bool IsSceneExported(Guid sceneId) => bridge.TryGet()?.ExportedScenes.ContainsKey(sceneId) ?? false;

    internal async Task HandleAsync(MatterBridgeSceneActivate activate)
    {
        var sw = Stopwatch.StartNew();
        MatterBridgeCommandResponse response;

        if (!Guid.TryParse(activate.SceneId, out var sceneId))
        {
            response = MatterBridgeProjection.ToErrorResponse(
                activate.CorrelationId, MatterBridgeProjection.NotVisibleReason, $"Invalid sceneId '{activate.SceneId}'.", sw.Elapsed.TotalMilliseconds);
        }
        else
        {
            response = await ActivateAsync(activate, sceneId, sw).ConfigureAwait(false);
        }

        await SendResponseAsync(response).ConfigureAwait(false);
    }

    private async Task SendResponseAsync(MatterBridgeCommandResponse response)
    {
        using var limit = new CancellationTokenSource(MatterBridgeAcceptedAction.Limit, time());
        await sender.SendCommandAsync(
            MatterBridgeCommandKinds.SceneResponse,
            MatterBridgeSessionFrames.CreateSceneResponseCommand(response, Guid.NewGuid()),
            response, limit.Token).ConfigureAwait(false);
    }

    private async Task<MatterBridgeCommandResponse> ActivateAsync(MatterBridgeSceneActivate activate, Guid sceneId, Stopwatch sw)
    {
        using var limit = new CancellationTokenSource(MatterBridgeAcceptedAction.Limit, time());
        try
        {
            if (!IsSceneExported(sceneId))
            {
                return MatterBridgeProjection.ToErrorResponse(
                    activate.CorrelationId, MatterBridgeProjection.NotVisibleReason, $"Scene '{activate.SceneId}' is not exported to the bridge.", sw.Elapsed.TotalMilliseconds);
            }

            RequireSceneControlGrant();
            using var scope = scopeFactory.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<ISceneService>()
                .ActivateSceneAsync(options.BridgeIdentityId!.Value, sceneId, limit.Token)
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
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            return MatterBridgeProjection.ToErrorResponse(
                activate.CorrelationId, MatterBridgeAcceptedAction.UnconfirmedReason, MatterBridgeAcceptedAction.UnconfirmedMessage,
                sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            return MatterBridgeProjection.ToErrorResponse(
                activate.CorrelationId, "Rejected", ex.Message, sw.Elapsed.TotalMilliseconds);
        }
    }
}
