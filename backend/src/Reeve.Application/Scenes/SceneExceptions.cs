using System;

namespace Reeve.Application.Scenes;

public sealed class SceneNotFoundException(Guid sceneId) : Exception($"Scene '{sceneId}' was not found.")
{
    public Guid SceneId { get; } = sceneId;
}

public sealed class SceneAccessDeniedException(Guid sceneId)
    : UnauthorizedAccessException($"Access to scene '{sceneId}' is denied.")
{
    public Guid SceneId { get; } = sceneId;
}
