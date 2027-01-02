namespace Reeve.Application.Repositories;

public interface IOciArtifactClient
{
    Task<OciArtifact> PullArtifactAsync(string reference, string? token, CancellationToken cancellationToken = default);

    Task<OciPluginDescriptor> GetPluginDescriptorAsync(string reference, string? token, CancellationToken cancellationToken = default);

    Task<string?> ResolveManifestDigestAsync(string reference, string? token, CancellationToken cancellationToken = default);

    Task<byte[]> PullBlobAsync(string reference, string digest, string? token, long? maxBytes = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ListTagsAsync(string reference, string? token, CancellationToken cancellationToken = default);
}

public sealed record OciArtifact(byte[] Content, string Digest, string MediaType);

public sealed record OciPluginDescriptor(
    byte[] ConfigBlob,
    string ConfigMediaType,
    string LayerDigest,
    string LayerMediaType,
    string ManifestDigest);

public class OciPullException(string message) : Exception(message);

public sealed class OciRepositoryNotFoundException(OciReference reference)
    : OciPullException($"OCI repository '{reference.Registry}/{reference.Repository}' was not found or is private.");

public sealed class OciBlobTooLargeException(long sizeBytes, long maxBytes)
    : OciPullException($"OCI blob is {sizeBytes} bytes, which exceeds the caller's cap of {maxBytes} bytes.")
{
    public long SizeBytes { get; } = sizeBytes;

    public long MaxBytes { get; } = maxBytes;
}
