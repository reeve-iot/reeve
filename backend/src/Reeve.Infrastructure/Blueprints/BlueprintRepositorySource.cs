using Reeve.Domain.Entities;
using Reeve.Infrastructure.Repositories;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintRepositorySource
{
    public const string GitHubHost = "github.com";
    public const string PathPlaceholder = "{path}";
    public const string BranchPlaceholder = "{branch}";

    private const string ManifestFileName = "reeve-blueprints.json";
    private const string GitLabComHost = "gitlab.com";

    public static string ManifestUrl(BlueprintRepository repo)
    {
        if (!string.IsNullOrWhiteSpace(repo.RawUrlTemplate))
        {
            var path = $"{repo.Path.TrimEnd('/')}/{ManifestFileName}";
            return repo.RawUrlTemplate
                .Replace(BranchPlaceholder, repo.EffectiveRef)
                .Replace(PathPlaceholder, path.TrimStart('/'));
        }

        var pathPart = repo.Path.Trim('/');
        var filePath = string.IsNullOrWhiteSpace(pathPart) ? ManifestFileName : $"{pathPart}/{ManifestFileName}";
        return HostedFileUrl(repo, filePath);
    }

    public static string FileUrl(BlueprintRepository repo, string file)
    {
        if (!string.IsNullOrWhiteSpace(repo.RawUrlTemplate))
        {
            return repo.RawUrlTemplate
                .Replace(BranchPlaceholder, repo.EffectiveRef)
                .Replace(PathPlaceholder, file.TrimStart('/'));
        }

        return HostedFileUrl(repo, file.TrimStart('/'));
    }

    public static Task<HttpResponseMessage> SendAuthorizedGetAsync(
        HttpClient client, string url, string repoUrl, string? token, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        RepositoryAuthorization.ApplyIfScoped(request, repoUrl, token);
        return client.SendAsync(request, cancellationToken);
    }

    private static string HostedFileUrl(BlueprintRepository repo, string filePath)
    {
        if (!Uri.TryCreate(repo.Url, UriKind.Absolute, out var uri))
            return repo.Url;

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 2)
            return repo.Url;

        var owner = segments[0];
        var repoName = segments[1];

        if (uri.Host.Equals(GitHubHost, StringComparison.OrdinalIgnoreCase))
            return $"https://raw.githubusercontent.com/{owner}/{repoName}/{repo.EffectiveRef}/{filePath}";
        if (uri.Host.Equals(GitLabComHost, StringComparison.OrdinalIgnoreCase))
            return $"https://gitlab.com/{owner}/{repoName}/-/raw/{repo.EffectiveRef}/{filePath}";
        if (IsSelfHostedGitLab(uri))
            return GitLabApiRawUrl(uri.Host, owner, repoName, filePath, repo.EffectiveRef);

        return repo.Url;
    }

    private static bool IsSelfHostedGitLab(Uri uri) =>
        !uri.Host.Equals(GitHubHost, StringComparison.OrdinalIgnoreCase)
        && !uri.Host.Equals(GitLabComHost, StringComparison.OrdinalIgnoreCase)
        && uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase);

    private static string GitLabApiRawUrl(string host, string owner, string repoName, string filePath, string effectiveRef)
    {
        var projectPath = Uri.EscapeDataString($"{owner}/{repoName}");
        var encodedFile = Uri.EscapeDataString(filePath.TrimStart('/'));
        var encodedRef = Uri.EscapeDataString(effectiveRef);
        return $"https://{host}/api/v4/projects/{projectPath}/repository/files/{encodedFile}/raw?ref={encodedRef}";
    }
}
