using Reeve.Infrastructure.Cameras.MediaPlane;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

internal sealed class FixedMediaPlaneSettings(MediaPlaneSettings current) : IMediaPlaneSettings
{
    public MediaPlaneSettings Current { get; set; } = current;

    public static FixedMediaPlaneSettings Of(MediaPlaneSettings current) => new(current);
}
