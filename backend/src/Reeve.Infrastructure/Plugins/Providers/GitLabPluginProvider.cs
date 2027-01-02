using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.Providers;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Repositories;

namespace Reeve.Infrastructure.Plugins.Providers;

public sealed class GitLabPluginProvider(
    IHttpClientFactory httpClientFactory,
    RepositoryHostPolicy hostPolicy,
    IOptions<PluginsOptions> pluginsOptions,
    ILogger<GitLabPluginProvider> logger) : IPluginProvider
{
    private const string ManifestAssetName = "reeve-plugin.json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };
    private readonly PluginsOptions options = pluginsOptions.Value;

    private readonly ConcurrentDictionary<string, IReadOnlyList<GitLabRelease>> assetLookups =
        new(StringComparer.OrdinalIgnoreCase);

    public ReleaseProviderKind Kind => ReleaseProviderKind.GitLab;

    public bool IsAllowedHost(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && hostPolicy.IsHostAllowed(uri.Host);

    private static bool TrySplitSlug(string slug, out string host, out string projectPath)
    {
        host = string.Empty;
        projectPath = string.Empty;
        var trimmed = slug.Trim().Trim('/');
        var firstSlash = trimmed.IndexOf('/');
        if (firstSlash <= 0) return false;
        host = trimmed[..firstSlash];
        projectPath = trimmed[(firstSlash + 1)..];
        return host.Contains('.') && projectPath.Contains('/');
    }

    public async Task<IReadOnlyList<ProviderRelease>> ListReleasesAsync(string slug, RepositoryToken? token, CancellationToken cancellationToken)
    {
        if (!TrySplitSlug(slug, out var host, out var projectPath))
            throw new PluginInstallFailedException("invalid_slug", $"GitLab slug '{slug}' must be host/group/project.");
        if (!hostPolicy.IsHostAllowed(host))
            throw new PluginInstallFailedException("untrusted_host", $"GitLab host '{host}' is not on the allowlist.");

        var client = httpClientFactory.CreateClient("blueprints");
        var apiUrl = $"https://{host}/api/v4/projects/{Uri.EscapeDataString(projectPath)}/releases?per_page={options.MaxReleasesPerRepo}";

        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        ApplyToken(request, token);
        using var response = await client.SendAsync(request, cancellationToken);
        RepositoryAuthorization.RefuseWithheldFailure(response, request, token, RepositoryProviderKind.GitLab);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new PluginInstallFailedException(PluginRepositoryService.RepositoryNotOnHostCode, $"GitLab project '{slug}' was not found or is private.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new PluginInstallFailedException("sync_error", $"GitLab returned {(int)response.StatusCode} for project '{slug}'.");
        }

        var releases = await JsonSerializer.DeserializeAsync<List<GitLabRelease>>(
            await response.Content.ReadAsStreamAsync(cancellationToken), JsonOptions, cancellationToken) ?? [];

        var projected = new List<ProviderRelease>(releases.Count);
        foreach (var release in releases)
        {
            if (string.IsNullOrWhiteSpace(release.TagName)) continue;
            var version = release.TagName.TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(version)) continue;

            var manifestLink = release.Assets?.Links?.FirstOrDefault(l =>
                string.Equals(l.Name, ManifestAssetName, StringComparison.OrdinalIgnoreCase));
            if (manifestLink == null)
            {
                logger.LogWarning("GitLab provider: release {Version} on {Slug} has no '{Manifest}' asset link; skipping.", version, slug, ManifestAssetName);
                continue;
            }

            projected.Add(new ProviderRelease(
                Version: version,
                ReleasedAtUtc: release.ReleasedAt ?? DateTimeOffset.UtcNow,
                ManifestAssetUrl: manifestLink.BestUrl,
                DllAssetName: string.Empty,
                DllAssetUrl: string.Empty));
        }

        assetLookups[slug] = releases;
        return projected;
    }

    public string? ResolveAssetUrl(string slug, string version, string assetName)
    {
        if (!assetLookups.TryGetValue(slug, out var releases)) return null;
        var release = releases.FirstOrDefault(r =>
            string.Equals((r.TagName ?? string.Empty).TrimStart('v', 'V'), version, StringComparison.OrdinalIgnoreCase));
        var link = release?.Assets?.Links?.FirstOrDefault(l => string.Equals(l.Name, assetName, StringComparison.OrdinalIgnoreCase));
        return link?.BestUrl;
    }

    public async Task<Stream> DownloadAssetAsync(string assetUrl, RepositoryToken? token, CancellationToken cancellationToken)
    {
        if (!IsAllowedHost(assetUrl))
            throw new PluginInstallFailedException("untrusted_host", "Asset URL host is not on the GitLab allowlist.");

        var client = httpClientFactory.CreateClient("blueprints");
        var request = new HttpRequestMessage(HttpMethod.Get, assetUrl);
        ApplyToken(request, token);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        RepositoryAuthorization.RefuseWithheldFailure(response, request, token, RepositoryProviderKind.GitLab);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStreamAsync(cancellationToken);
    }

    public async Task<string> DownloadManifestAsync(string manifestUrl, RepositoryToken? token, CancellationToken cancellationToken)
    {
        if (!IsAllowedHost(manifestUrl))
            throw new PluginInstallFailedException("untrusted_host", "Manifest URL host is not on the GitLab allowlist.");

        var client = httpClientFactory.CreateClient("blueprints");
        using var request = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
        ApplyToken(request, token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        RepositoryAuthorization.RefuseWithheldFailure(response, request, token, RepositoryProviderKind.GitLab);
        response.EnsureSuccessStatusCode();

        return await GitHubPluginProvider.ReadCappedManifestAsync(response.Content, cancellationToken);
    }

    private static void ApplyToken(HttpRequestMessage request, RepositoryToken? token)
    {
        if (RepositoryAuthorization.ApplyIfScoped(request, token, RepositoryProviderKind.GitLab))
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private sealed class GitLabRelease
    {
        public string? TagName { get; set; }
        public DateTimeOffset? ReleasedAt { get; set; }
        public GitLabAssets? Assets { get; set; }
    }

    private sealed class GitLabAssets
    {
        public List<GitLabLink>? Links { get; set; }
    }

    private sealed class GitLabLink
    {
        public string Name { get; set; } = "";
        public string? Url { get; set; }
        public string? DirectAssetUrl { get; set; }
        public string BestUrl => !string.IsNullOrWhiteSpace(DirectAssetUrl) ? DirectAssetUrl : Url ?? "";
    }
}
