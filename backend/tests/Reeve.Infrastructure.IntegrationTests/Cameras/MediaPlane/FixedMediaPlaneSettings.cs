using Reeve.Infrastructure.Cameras.MediaPlane;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.MediaPlane;

internal sealed class FixedMediaPlaneSettings(MediaPlaneSettings current) : IMediaPlaneSettings
{
    public MediaPlaneSettings Current { get; } = current;
}
