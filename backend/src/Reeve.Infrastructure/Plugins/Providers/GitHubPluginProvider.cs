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

public sealed class GitHubPluginProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<PluginsOptions> pluginsOptions,
    ILogger<GitHubPluginProvider> logger) : IPluginProvider
{
    private const string ManifestAssetName = "reeve-plugin.json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    private readonly PluginsOptions options = pluginsOptions.Value;

    public ReleaseProviderKind Kind => ReleaseProviderKind.GitHub;

    public bool IsAllowedHost(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && GitHubAllowlistHandler.AllowedHosts.Contains(uri.Host);
    }

    public async Task<IReadOnlyList<ProviderRelease>> ListReleasesAsync(string slug, RepositoryToken? token, CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient("github");
        var allReleases = new List<GitHubRelease>();
        var nextUrl = $"/repos/{slug}/releases?per_page=30";

        while (!string.IsNullOrEmpty(nextUrl))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(client.BaseAddress!, nextUrl));
            ApplyToken(request, token);
            using var response = await client.SendAsync(request, cancellationToken);
            RepositoryAuthorization.RefuseWithheldFailure(response, request, token, RepositoryProviderKind.GitHub);
            ThrowForFailedPage(response, slug);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var page = await JsonSerializer.DeserializeAsync<List<GitHubRelease>>(stream, JsonOptions, cancellationToken);
            if (page != null) allReleases.AddRange(page);

            nextUrl = NextPageUrl(response);

            if (allReleases.Count >= options.MaxReleasesPerRepo) break;
        }

        var projected = ProjectReleases(allReleases, slug);

        assetLookups[slug] = allReleases;
        return projected;
    }

    private static void ThrowForFailedPage(HttpResponseMessage response, string slug)
    {
        if ((int)response.StatusCode == 429)
        {
            var retryAfter = response.Headers.RetryAfter?.Delta?.TotalSeconds
                ?? (response.Headers.RetryAfter?.Date.HasValue == true
                    ? (response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow).TotalSeconds
                    : (double?)null);
            throw new PluginInstallFailedException("rate_limited", $"GitHub returned 429 (retry-after {retryAfter ?? -1:F0}s).");
        }

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new PluginInstallFailedException(PluginRepositoryService.RepositoryNotOnHostCode, $"GitHub repository '{slug}' was not found or is private.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new PluginInstallFailedException("sync_error", $"GitHub returned {(int)response.StatusCode} for repository '{slug}'.");
        }
    }

    private static string? NextPageUrl(HttpResponseMessage response)
    {
        string? nextUrl = null;
        if (response.Headers.TryGetValues("Link", out var linkValues))
        {
            foreach (var raw in linkValues)
            {
                var next = ParseNextLink(raw);
                if (next != null) { nextUrl = next; break; }
            }
        }

        return nextUrl;
    }

    private List<ProviderRelease> ProjectReleases(List<GitHubRelease> allReleases, string slug)
    {
        var projected = new List<ProviderRelease>(allReleases.Count);
        foreach (var release in allReleases)
        {
            if (string.IsNullOrWhiteSpace(release.TagName)) continue;
            var version = release.TagName.TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(version)) continue;

            var manifestAsset = release.Assets.FirstOrDefault(a => string.Equals(a.Name, ManifestAssetName, StringComparison.OrdinalIgnoreCase));
            if (manifestAsset == null)
            {
                logger.LogWarning("GitHub provider: release {Version} on {Slug} has no manifest asset; skipping.", version, slug);
                continue;
            }

            var releasedAt = release.PublishedAt ?? release.CreatedAt ?? DateTimeOffset.UtcNow;
            projected.Add(new ProviderRelease(
                Version: version,
                ReleasedAtUtc: releasedAt,
                ManifestAssetUrl: manifestAsset.Url,
                DllAssetName: string.Empty,
                DllAssetUrl: string.Empty));
        }

        return projected;
    }

    public string? ResolveAssetUrl(string slug, string version, string assetName)
    {
        if (!assetLookups.TryGetValue(slug, out var releases)) return null;
        var release = releases.FirstOrDefault(r =>
            string.Equals((r.TagName ?? string.Empty).TrimStart('v', 'V'), version, StringComparison.OrdinalIgnoreCase));
        if (release == null) return null;
        var asset = release.Assets.FirstOrDefault(a => string.Equals(a.Name, assetName, StringComparison.OrdinalIgnoreCase));
        return asset?.Url;
    }

    public async Task<Stream> DownloadAssetAsync(string assetUrl, RepositoryToken? token, CancellationToken cancellationToken)
    {
        if (!IsAllowedHost(assetUrl))
            throw new PluginInstallFailedException("untrusted_host", $"Asset URL host is not on the GitHub allowlist: {assetUrl}.");

        var client = httpClientFactory.CreateClient("github");
        using var req = new HttpRequestMessage(HttpMethod.Get, assetUrl);
        req.Headers.Accept.Clear();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        ApplyToken(req, token);

        var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        RepositoryAuthorization.RefuseWithheldFailure(response, req, token, RepositoryProviderKind.GitHub);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStreamAsync(cancellationToken);
    }

    public async Task<string> DownloadManifestAsync(string manifestUrl, RepositoryToken? token, CancellationToken cancellationToken)
    {
        if (!IsAllowedHost(manifestUrl))
            throw new PluginInstallFailedException("untrusted_host", $"Manifest URL host is not on the GitHub allowlist: {manifestUrl}.");

        var client = httpClientFactory.CreateClient("github");
        using var req = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
        req.Headers.Accept.Clear();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        ApplyToken(req, token);
        using var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        RepositoryAuthorization.RefuseWithheldFailure(response, req, token, RepositoryProviderKind.GitHub);
        response.EnsureSuccessStatusCode();

        return await ReadCappedManifestAsync(response.Content, cancellationToken);
    }

    private static void ApplyToken(HttpRequestMessage request, RepositoryToken? token) =>
        RepositoryAuthorization.ApplyIfScoped(request, token, RepositoryProviderKind.GitHub);

    internal static async Task<string> ReadCappedManifestAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long len && len > Reeve.PluginPackaging.PluginManifestLimits.MaxManifestBytes)
            throw PluginManifestSize.TooLarge(len);

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            total += read;
            if (total > Reeve.PluginPackaging.PluginManifestLimits.MaxManifestBytes)
                throw PluginManifestSize.TooLarge(total);
            buffer.Write(chunk, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<GitHubRelease>> assetLookups
        = new(StringComparer.OrdinalIgnoreCase);

    private static string? ParseNextLink(string linkHeader)
    {
        foreach (var part in linkHeader.Split(','))
        {
            var segments = part.Split(';');
            if (segments.Length < 2) continue;

            var url = segments[0].Trim();
            if (url.StartsWith('<') && url.EndsWith('>'))
                url = url.Substring(1, url.Length - 2);
            else
                continue;

            for (var i = 1; i < segments.Length; i++)
            {
                var rel = segments[i].Trim();
                if (string.Equals(rel, "rel=\"next\"", StringComparison.OrdinalIgnoreCase))
                    return url;
            }
        }
        return null;
    }

    private sealed class GitHubRelease
    {
        public string? TagName { get; set; }
        public DateTimeOffset? PublishedAt { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public List<GitHubReleaseAsset> Assets { get; set; } = new();
    }

    private sealed class GitHubReleaseAsset
    {
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";
    }
}
