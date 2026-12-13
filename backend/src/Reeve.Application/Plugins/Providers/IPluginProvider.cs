using Reeve.Application.Repositories;

namespace Reeve.Application.Plugins.Providers;

public interface IPluginProvider
{
    ReleaseProviderKind Kind { get; }

    Task<IReadOnlyList<ProviderRelease>> ListReleasesAsync(string slug, RepositoryToken? token, CancellationToken cancellationToken);

    Task<Stream> DownloadAssetAsync(string assetUrl, RepositoryToken? token, CancellationToken cancellationToken);

    Task<string> DownloadManifestAsync(string manifestUrl, RepositoryToken? token, CancellationToken cancellationToken);

    bool IsAllowedHost(string url);

    string? ResolveAssetUrl(string slug, string version, string assetName);
}

public enum ReleaseProviderKind
{
    GitHub = 0,
    GitLab = 2,
}

public sealed record ProviderRelease(
    string Version,
    DateTimeOffset ReleasedAtUtc,
    string ManifestAssetUrl,
    string DllAssetName,
    string DllAssetUrl);
