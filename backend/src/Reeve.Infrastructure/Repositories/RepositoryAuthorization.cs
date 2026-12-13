using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Egress;
using Reeve.Infrastructure.Persistence;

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
        await db.RepositoryCredentials.AnyAsync(c => c.Id == credentialId, cancellationToken);

    internal static async Task<bool> CredentialMatchesRepositoryHostAsync(
        ReeveDbContext db, Guid credentialId, string repositoryUrl, CancellationToken cancellationToken)
    {
        var host = await db.RepositoryCredentials.AsNoTracking()
            .Where(c => c.Id == credentialId)
            .Select(c => c.Host)
            .SingleOrDefaultAsync(cancellationToken);
        return Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var repository)
            && string.Equals(host, repository.Host, StringComparison.OrdinalIgnoreCase);
    }

    public const string UnscopedCredentialReason = Reeve.Application.Repositories.RepositoryCredentialScope.UnscopedReason;

    public const string UnscopedCredentialDetail = Reeve.Application.Repositories.RepositoryCredentialScope.UnscopedDetail;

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
        if (projectPath.Length == 0 || GitLabRedirects.HasDotSegment(req.AbsolutePath))
            return false;

        var requestPath = req.AbsolutePath.Trim('/');
        if (requestPath.Equals(projectPath, StringComparison.OrdinalIgnoreCase)
            || requestPath.StartsWith(projectPath + "/", StringComparison.OrdinalIgnoreCase))
            return true;

        return GitLabRedirects.ApiProjectOf(req) is { } apiProject
            && apiProject.Equals(Uri.UnescapeDataString(projectPath), StringComparison.OrdinalIgnoreCase);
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
}
