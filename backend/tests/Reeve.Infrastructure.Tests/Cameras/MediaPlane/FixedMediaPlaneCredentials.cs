using Reeve.Infrastructure.Cameras.MediaPlane;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

internal sealed class FixedMediaPlaneCredentials(string password = "plane-password", string ingestSecret = "an-ingest-secret")
    : IMediaPlaneCredentials
{
    public int Calls { get; private set; }

    public Task<MediaPlaneSecrets> EnsureAsync(CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(new MediaPlaneSecrets(password, ingestSecret));
    }

    public Task<MediaPlaneSecrets?> ReadAsync(CancellationToken cancellationToken) =>
        Task.FromResult<MediaPlaneSecrets?>(new MediaPlaneSecrets(password, ingestSecret));
}
