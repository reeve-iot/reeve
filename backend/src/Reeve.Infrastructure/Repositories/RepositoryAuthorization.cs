using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Repositories;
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

    public sealed record AssignmentRefusal(string Reason, string Detail);

    public static async Task<AssignmentRefusal?> CredentialAssignmentRefusalAsync(
        ReeveDbContext db, Guid credentialId, string repositoryUrl, CancellationToken cancellationToken)
    {
        var host = await db.RepositoryCredentials.AsNoTracking()
            .Where(c => c.Id == credentialId)
            .Select(c => c.Host)
            .FirstOrDefaultAsync(cancellationToken);
        if (host is null)
            return new AssignmentRefusal(UnassignableCredentialReason, UnassignableCredentialDetail);
        if (!CredentialScope.TryParse(host, out var scope))
            return new AssignmentRefusal(RepositoryCredentialHostInvalidException.ReasonCode,
                $"The credential is stored with the host '{host}', which is not a host name, host:port or https URL with no path. Add the credential again with a valid host.");
        if (!Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var repository) || !scope.Authorizes(repository))
            return new AssignmentRefusal(RepositoryCredentialOutOfScopeException.ReasonCode,
                $"The credential is scoped to '{scope.Authority}' and the repository is at '{(repository is null ? repositoryUrl : CredentialScope.Describe(repository))}'. Assign a credential whose host is the repository's.");
        return null;
    }

    public const string UnscopedCredentialReason = Reeve.Application.Repositories.RepositoryCredentialScope.UnscopedReason;

    public const string UnscopedCredentialDetail = Reeve.Application.Repositories.RepositoryCredentialScope.UnscopedDetail;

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

    public static async Task<RepositoryTokenGrant> GrantAsync(
        IRepositoryCredentialStore credentialStore, Guid? credentialId, string repositoryUrl, CancellationToken cancellationToken) =>
        credentialId is Guid id && Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var repository)
            ? await credentialStore.GetTokenAsync(id, repository, cancellationToken)
            : RepositoryTokenGrant.None;

    public static void ApplyIfScoped(HttpRequestMessage request, string repositoryUrl, string? token)
    {
        if (ShouldSendCredentialTo(repositoryUrl, request.RequestUri?.AbsoluteUri))
            Apply(request, ProviderForHost(repositoryUrl), token);
    }

    public static bool ShouldSendCredentialTo(string? repoUrl, string? requestUrl) =>
        Uri.TryCreate(repoUrl, UriKind.Absolute, out var repo)
        && repo.Scheme == Uri.UriSchemeHttps
        && Uri.TryCreate(requestUrl, UriKind.Absolute, out var request)
        && CredentialScope.Of(repo).Authorizes(request);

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
