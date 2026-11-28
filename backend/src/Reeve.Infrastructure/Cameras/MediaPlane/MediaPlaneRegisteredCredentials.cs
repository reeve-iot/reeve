using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneRegisteredCredentials
{
    private readonly ConcurrentDictionary<string, string> registered = new(StringComparer.Ordinal);

    public void Registered(string path, string fingerprint) => registered[path] = fingerprint;

    public void Forgotten(string path) => registered.TryRemove(path, out _);

    public bool KnownToDiffer(string path, string fingerprint) =>
        registered.TryGetValue(path, out var known) && !string.Equals(known, fingerprint, StringComparison.Ordinal);
}
