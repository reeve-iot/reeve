using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Repositories;

public static class RepositoryAuthorization
{
    public static void Apply(HttpRequestMessage request, RepositoryProviderKind provider, string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;

        switch (provider)
        {
            case RepositoryProviderKind.GitLab:
                request.Headers.Remove("PRIVATE-TOKEN");
                request.Headers.Add("PRIVATE-TOKEN", token);
                break;

            case RepositoryProviderKind.GitHub:
            default:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                break;
        }
    }

    public static RepositoryProviderKind ProviderForHost(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase)
            ? RepositoryProviderKind.GitLab
            : RepositoryProviderKind.GitHub;

    public const string UnassignableCredentialReason = "credential_not_assignable";

    public const string UnassignableCredentialDetail = "The credential does not exist or cannot be assigned to a repository.";

    public static async Task<bool> CredentialIsAssignableAsync(ReeveDbContext db, Guid credentialId, CancellationToken cancellationToken) =>
        credentialId != SeedIds.OfficialIndexCredentialId
        && await db.RepositoryCredentials.AnyAsync(c => c.Id == credentialId, cancellationToken);

    public const string UnscopedCredentialReason = Reeve.Application.Repositories.RepositoryCredentialScope.UnscopedReason;

    public const string UnscopedCredentialDetail = Reeve.Application.Repositories.RepositoryCredentialScope.UnscopedDetail;

    private const string GitLabProjectsApiPrefix = "/api/v4/projects/";

    private static readonly string[] GitHubCredentialHosts =
        ["github.com", "api.github.com", "raw.githubusercontent.com", "codeload.github.com"];

    public static bool IsHttps(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    public static bool CredentialCanBeScopedTo(string? repoUrl)
    {
        if (!Uri.TryCreate(repoUrl, UriKind.Absolute, out var repo))
            return false;

        return ProviderForHost(repoUrl) == RepositoryProviderKind.GitHub
            || (repo.Scheme == Uri.UriSchemeHttps && GitLabProjectPath(repo).Length > 0);
    }

    public static string GitLabProjectPathOf(string? repoUrl) =>
        Uri.TryCreate(repoUrl, UriKind.Absolute, out var repo) ? Uri.UnescapeDataString(GitLabProjectPath(repo)) : string.Empty;

    public static void ApplyIfScoped(HttpRequestMessage request, string repositoryUrl, string? token)
    {
        if (ShouldSendCredentialTo(repositoryUrl, request.RequestUri?.AbsoluteUri))
            Apply(request, ProviderForHost(repositoryUrl), token);
    }

    public static bool ShouldSendCredentialTo(string? repoUrl, string? requestUrl)
    {
        if (!Uri.TryCreate(repoUrl, UriKind.Absolute, out var repo)
            || !Uri.TryCreate(requestUrl, UriKind.Absolute, out var req)
            || req.Scheme != Uri.UriSchemeHttps)
            return false;

        if (ProviderForHost(repoUrl) == RepositoryProviderKind.GitHub)
            return GitHubCredentialHosts.Contains(req.Host, StringComparer.OrdinalIgnoreCase);

        if (!req.Host.Equals(repo.Host, StringComparison.OrdinalIgnoreCase) || req.Port != repo.Port)
            return false;

        var projectPath = GitLabProjectPath(repo);
        if (projectPath.Length == 0 || HasDotSegment(req.AbsolutePath))
            return false;

        var requestPath = req.AbsolutePath.Trim('/');
        if (requestPath.Equals(projectPath, StringComparison.OrdinalIgnoreCase)
            || requestPath.StartsWith(projectPath + "/", StringComparison.OrdinalIgnoreCase))
            return true;

        return ApiProjectOf(req) is { } apiProject
            && apiProject.Equals(Uri.UnescapeDataString(projectPath), StringComparison.OrdinalIgnoreCase);
    }

    public static bool StaysInGitLabProject(Uri from, Uri to) =>
        from.Scheme == Uri.UriSchemeHttps
        && to.Scheme == Uri.UriSchemeHttps
        && from.Host.Equals(to.Host, StringComparison.OrdinalIgnoreCase)
        && from.Port == to.Port
        && GitLabProjectOfRequest(from) is { } source
        && GitLabProjectOfRequest(to) is { } target
        && source.Equals(target, StringComparison.OrdinalIgnoreCase);

    private static string? ApiProjectOf(Uri request)
    {
        if (!request.AbsolutePath.StartsWith(GitLabProjectsApiPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var afterPrefix = request.AbsolutePath[GitLabProjectsApiPrefix.Length..];
        var slash = afterPrefix.IndexOf('/');
        return Uri.UnescapeDataString(slash >= 0 ? afterPrefix[..slash] : afterPrefix);
    }

    private static string? GitLabProjectOfRequest(Uri request)
    {
        if (HasDotSegment(request.AbsolutePath))
            return null;

        if (ApiProjectOf(request) is { } apiProject)
            return apiProject.Contains('/') ? apiProject : null;

        var segments = request.AbsolutePath.Trim('/').Split('/');
        var marker = Array.IndexOf(segments, "-");
        if (marker < 2 || segments[..marker].Any(segment => segment.Contains("%2F", StringComparison.OrdinalIgnoreCase)))
            return null;
        return Uri.UnescapeDataString(string.Join('/', segments[..marker]));
    }

    private static string GitLabProjectPath(Uri repo)
    {
        var segments = repo.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var marker = Array.IndexOf(segments, "-");
        var projectPath = string.Join('/', marker >= 0 ? segments[..marker] : segments);
        if (projectPath.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            projectPath = projectPath[..^4].TrimEnd('/');
        return projectPath;
    }

    private static bool HasDotSegment(string escapedPath) =>
        escapedPath.Split('/').Select(Uri.UnescapeDataString).Any(segment => segment is "." or "..");
}
