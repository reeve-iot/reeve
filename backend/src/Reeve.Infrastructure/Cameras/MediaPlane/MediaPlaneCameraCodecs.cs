using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneCameraCodecs
{
    private readonly ConcurrentDictionary<string, string> seen = new(StringComparer.Ordinal);

    public string? Reconcile(string path, string? observed)
    {
        if (observed is null)
        {
            return seen.GetValueOrDefault(path);
        }

        seen[path] = observed;
        return observed;
    }
}
