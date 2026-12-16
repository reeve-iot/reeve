using Reeve.Infrastructure.Cameras.MediaPlane;

namespace Reeve.Api.Tests.Controllers;

internal sealed class FixedMediaPlaneSettings(MediaPlaneSettings current) : IMediaPlaneSettings
{
    public MediaPlaneSettings Current { get; } = current;
}
