using System.Security.Cryptography;
using System.Text.Json;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Egress;
using Reeve.Infrastructure.Repositories;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintRevisionProbe
{
    public static bool UsesProviderApi(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals(BlueprintRepositorySource.GitHubHost, StringComparison.OrdinalIgnoreCase)
            || uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase));

    public static async Task<string?> GetCurrentCommitShaAsync(
        HttpClient client, RepositoryHostPolicy hostPolicy, BlueprintRepository repo, string? token, CancellationToken cancellationToken)
    {
        try
        {
            if (!Uri.TryCreate(repo.Url, UriKind.Absolute, out var uri))
                return null;

            if (uri.Host.Equals(BlueprintRepositorySource.GitHubHost, StringComparison.OrdinalIgnoreCase))
                return await GitHubShaAsync(client, hostPolicy, repo, uri, token, cancellationToken);
            if (uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase))
                return await GitLabShaAsync(client, hostPolicy, repo, uri, token, cancellationToken);
            return await ManifestHashAsync(client, hostPolicy, repo, token, cancellationToken);
        }
        catch (Exception ex) when (ex is not EgressDestinationRefusedException and not RepositoryCredentialWithheldException)
        {
            return null;
        }
    }

    private static async Task<string?> GitHubShaAsync(
        HttpClient client, RepositoryHostPolicy hostPolicy, BlueprintRepository repo, Uri uri, string? token, CancellationToken cancellationToken)
    {
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 2)
            return null;
        var owner = segments[0];
        var repoName = segments[1];
        var apiUrl = $"https://{BlueprintRepositorySource.GitHubApiHost}/repos/{owner}/{repoName}/commits/{repo.EffectiveRef}";
        using var req = BlueprintRepositorySource.CreateGetRequest(hostPolicy, apiUrl, repo.Url, token, githubRevisionProbe: true);
        req.Headers.Add("Accept", "application/vnd.github.sha");
        req.Headers.Add("User-Agent", Reeve.Infrastructure.Versioning.HostUserAgent.Value);
        using var response = await client.SendAsync(req, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private static async Task<string?> GitLabShaAsync(
        HttpClient client, RepositoryHostPolicy hostPolicy, BlueprintRepository repo, Uri uri, string? token, CancellationToken cancellationToken)
    {
        var projectPath = RepositoryAuthorization.GitLabProjectPathOf(repo.Url);
        if (!projectPath.Contains('/'))
            return null;
        var authority = uri.Scheme == Uri.UriSchemeHttps ? uri.Authority : uri.Host;
        var apiUrl = $"https://{authority}/api/v4/projects/{Uri.EscapeDataString(projectPath)}/repository/commits/{Uri.EscapeDataString(repo.EffectiveRef)}";
        using var req = BlueprintRepositorySource.CreateGetRequest(hostPolicy, apiUrl, repo.Url, token);
        using var response = await client.SendAsync(req, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("id", out var idEl))
            return idEl.GetString();
        return null;
    }

    private static async Task<string?> ManifestHashAsync(
        HttpClient client, RepositoryHostPolicy hostPolicy, BlueprintRepository repo, string? token, CancellationToken cancellationToken)
    {
        var manifestUrl = BlueprintRepositorySource.ManifestUrl(repo);
        using var manifestResponse = await BlueprintRepositorySource.SendAuthorizedGetAsync(client, hostPolicy, manifestUrl, repo.Url, token, cancellationToken);
        if (!manifestResponse.IsSuccessStatusCode)
            return null;
        var manifestBytes = await manifestResponse.Content.ReadAsByteArrayAsync(cancellationToken);
        var manifestHash = SHA256.HashData(manifestBytes);
        return "content:" + Convert.ToHexString(manifestHash).ToLowerInvariant();
    }
}
