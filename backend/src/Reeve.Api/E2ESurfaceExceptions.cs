namespace Reeve.Api;

public sealed class E2ESurfaceMissingException(string expectedPath) : InvalidOperationException(
    $"The environment is '{E2ESurface.EnvironmentName}', but {expectedPath} is not a Reeve E2E surface. " +
    $"The E2E environment runs only on the E2E image (backend/Dockerfile, target e2e), which adds that assembly to the production image. " +
    $"A production image never runs as '{E2ESurface.EnvironmentName}'.")
{
    public string ExpectedPath { get; } = expectedPath;
}
