using System.Diagnostics.CodeAnalysis;

namespace Reeve.PluginAbstractions.Cameras;

/// <summary>Thrown when a media path cannot be composed safely: a plugin path or template that would
/// leave the declared origin, a template that is not event-scoped, or an event id outside the accepted set.</summary>
public sealed class InvalidCameraMediaOriginException(string message) : Exception(message);

/// <summary>The closed character set an event id must fall inside before composition into a path:
/// unreserved RFC 3986 characters minus <c>~</c> — no <c>/</c>, <c>%</c>, <c>?</c>, <c>#</c>, <c>:</c>.</summary>
public static class CameraEventId
{
    /// <summary>Frigate's tracked-object ids run to about 26 characters; 128 is headroom, not a promise.</summary>
    public const int MaxLength = 128;

    public static bool IsValid([NotNullWhen(true)] string? eventId)
    {
        if (string.IsNullOrEmpty(eventId) || eventId.Length > MaxLength)
        {
            return false;
        }

        if (eventId.All(character => character == '.'))
        {
            return false;
        }

        foreach (var character in eventId)
        {
            var accepted = character is (>= 'a' and <= 'z')
                or (>= 'A' and <= 'Z')
                or (>= '0' and <= '9')
                or '.' or '_' or '-';

            if (!accepted)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Where a camera's media lives, as told by the owning plugin. There is deliberately no HLS path: the
/// host cannot serve a playlist's relative segment URIs, so declaring one would be ignored.</summary>
public sealed record CameraMediaOrigin(
    Uri BaseUri,
    string? SnapshotPath,
    string? MseStreamPath,
    IReadOnlyDictionary<string, string>? Headers = null)
{
    /// <summary>The token an event-scoped template must contain; the validated event id replaces it.</summary>
    public const string EventIdPlaceholder = "{eventId}";

    /// <summary>Extra request headers the workload expects, never null.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        Headers ?? new Dictionary<string, string>();

    /// <summary>Where the still frame kept for one detection lives — a rooted path carrying
    /// <see cref="EventIdPlaceholder"/>, e.g. <c>/api/events/{eventId}/snapshot.jpg</c>; null if none.</summary>
    public string? EventSnapshotPathTemplate { get; init; }

    /// <summary>The same for the detection's recorded clip, e.g. <c>/api/events/{eventId}/clip.mp4</c>.</summary>
    public string? EventClipPathTemplate { get; init; }

    public bool SupportsSnapshot => !string.IsNullOrWhiteSpace(SnapshotPath);
    public bool SupportsMse => !string.IsNullOrWhiteSpace(MseStreamPath);
    public bool SupportsEventSnapshot => !string.IsNullOrWhiteSpace(EventSnapshotPathTemplate);
    public bool SupportsEventClip => !string.IsNullOrWhiteSpace(EventClipPathTemplate);

    public Uri? ResolveSnapshotUri() => Resolve(SnapshotPath);
    public Uri? ResolveMseUri() => Resolve(MseStreamPath);

    public Uri? ResolveEventSnapshotUri(string eventId) => ResolveEvent(EventSnapshotPathTemplate, eventId);
    public Uri? ResolveEventClipUri(string eventId) => ResolveEvent(EventClipPathTemplate, eventId);

    private Uri? ResolveEvent(string? template, string eventId)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return null;
        }

        if (!CameraEventId.IsValid(eventId))
        {
            throw new InvalidCameraMediaOriginException(
                "The event id is not in the accepted character set (A-Z a-z 0-9 . _ -), is empty, is only "
                + $"dots, or is longer than {CameraEventId.MaxLength} characters.");
        }

        var pathEnd = template.IndexOfAny(['?', '#']);
        var scoped = template.IndexOf(EventIdPlaceholder, StringComparison.Ordinal);
        if (scoped < 0 || (pathEnd >= 0 && pathEnd < scoped))
        {
            throw new InvalidCameraMediaOriginException(
                $"Event media template '{template}' does not carry {EventIdPlaceholder} in the path it sends.");
        }

        return Resolve(template.Replace(EventIdPlaceholder, eventId, StringComparison.Ordinal));
    }

    private Uri? Resolve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || HasUpwardSegment(path))
        {
            throw new InvalidCameraMediaOriginException(
                $"Media path '{path}' is not a rooted path within the declared origin {BaseUri}.");
        }

        if (!Uri.TryCreate(BaseUri, path, out var candidate))
        {
            throw new InvalidCameraMediaOriginException($"'{path}' is not a usable media path.");
        }

        if (candidate.Scheme != BaseUri.Scheme
            || !string.Equals(candidate.Host, BaseUri.Host, StringComparison.OrdinalIgnoreCase)
            || candidate.Port != BaseUri.Port)
        {
            throw new InvalidCameraMediaOriginException(
                $"Media path '{path}' resolves outside the declared origin {BaseUri}.");
        }

        return candidate;
    }

    private static bool HasUpwardSegment(string path) => path
        .Split('/', StringSplitOptions.RemoveEmptyEntries)
        .Any(segment => segment.Replace("%2e", ".", StringComparison.OrdinalIgnoreCase) is "..");
}
