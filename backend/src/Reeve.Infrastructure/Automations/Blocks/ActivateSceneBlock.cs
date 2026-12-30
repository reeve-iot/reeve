using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Scenes;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class ActivateSceneBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        if (!inputs.TryGetValue("Scene", out var sceneObj) || sceneObj is not Guid sceneId)
            throw new ArgumentException("Input 'Scene' is required and must be a Scene.");
        var result = await context.Services.GetRequiredService<ISceneService>()
            .ActivateSceneAsync(context.UserId, sceneId, cancellationToken);
        if (result.SkippedActions.Count > 0)
        {
            if (result.DispatchedActionCount == 0)
                throw new SceneNotDeliveredException(sceneId, result.SkippedActions);
            context.Logger.LogWarning(
                "Scene {SceneId} delivered {Dispatched} action(s) and skipped {Skipped} ({Reasons}).",
                sceneId, result.DispatchedActionCount, result.SkippedActions.Count,
                SceneNotDeliveredException.SkipSummary(result.SkippedActions));
        }
        return new Dictionary<string, object?>();
    }
}

public sealed class ActivateSceneBlockFactory : IWorkflowBlockFactory
{
    internal const string SceneField = "Scene";

    public string BlockTypeId => "ActivateScene";
    public string DisplayName => "Activate Scene";
    public string Description => "Activates a scene by id.";
    public string Category => "Scenes";
    public bool IsIdempotent => true;
    public IReadOnlyCollection<BlockPortDefinition> Inputs => new[]
    {
        new BlockPortDefinition(SceneField, SceneField, ReevePorts.Scene, true)
    };
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => new[]
    {
        new BlockConfigFieldDefinition(SceneField, SceneField, ConfigFieldType.String, Required: false,
            Description: "The scene to activate."),
    };

    public IWorkflowBlockPlugin Create() => new ActivateSceneBlock();
}
