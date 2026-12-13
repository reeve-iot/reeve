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

    public static async Task<bool> CredentialIsAssignableAsync(ReeveDbContext db, Guid credentialId, CancellationToken cancellationToken) =>
        await db.RepositoryCredentials.AnyAsync(c => c.Id == credentialId, cancellationToken);

    public const string UnscopedCredentialReason = Reeve.Application.Repositories.RepositoryCredentialScope.UnscopedReason;

    public const string UnscopedCredentialDetail = Reeve.Application.Repositories.RepositoryCredentialScope.UnscopedDetail;

    private static IReadOnlySet<string> GitHubCredentialHosts => RepositoryCredentialHost.GitHubFamily;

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

    public static bool ApplyIfScoped(HttpRequestMessage request, string repositoryUrl, string? token) =>
        ApplyIfScoped(request, repositoryUrl, ProviderForHost(repositoryUrl), token);

    public static bool ApplyIfScoped(
        HttpRequestMessage request, string repositoryUrl, RepositoryProviderKind provider, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !ShouldSendCredentialTo(repositoryUrl, provider, request.RequestUri?.AbsoluteUri))
            return false;

        Apply(request, provider, token);
        request.Options.Set(
            SafeRedirectHandler.CredentialScopeKey, target => ShouldSendCredentialTo(repositoryUrl, provider, target.AbsoluteUri));
        return true;
    }

    public static bool ApplyIfScoped(HttpRequestMessage request, RepositoryToken? token) =>
        token is not null && ApplyIfScoped(request, token.RepositoryUrl, token.Value);

    public static bool ApplyIfScoped(HttpRequestMessage request, RepositoryToken? token, RepositoryProviderKind provider) =>
        token is not null && ApplyIfScoped(request, token.RepositoryUrl, provider, token.Value);

    public static bool ApplyToIndexRequest(HttpRequestMessage request, string indexUrl, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !ShouldSendIndexCredentialTo(indexUrl, request.RequestUri))
            return false;

        Apply(request, ProviderForHost(indexUrl), token);
        request.Options.Set(SafeRedirectHandler.CredentialScopeKey, target => ShouldSendIndexCredentialTo(indexUrl, target));
        return true;
    }

    public static void RefuseWithheldFailure(
        HttpResponseMessage response, HttpRequestMessage request, string repositoryUrl, string? token) =>
        RefuseWithheldFailure(response, request, repositoryUrl, ProviderForHost(repositoryUrl), token);

    public static void RefuseWithheldFailure(
        HttpResponseMessage response, HttpRequestMessage request, string repositoryUrl, RepositoryProviderKind provider,
        string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || response.IsSuccessStatusCode)
            return;

        var reached = response.RequestMessage?.RequestUri ?? request.RequestUri;
        if (reached is null || ShouldSendCredentialTo(repositoryUrl, provider, reached.AbsoluteUri))
            return;

        var failure = $"{(int)response.StatusCode} ({response.ReasonPhrase ?? response.StatusCode.ToString()})";
        response.Dispose();
        throw RepositoryCredentialWithheldException.OutOfScope(repositoryUrl, reached, failure);
    }

    public static void RefuseWithheldFailure(HttpResponseMessage response, HttpRequestMessage request, RepositoryToken? token)
    {
        if (token is not null)
            RefuseWithheldFailure(response, request, token.RepositoryUrl, token.Value);
    }

    public static void RefuseWithheldFailure(
        HttpResponseMessage response, HttpRequestMessage request, RepositoryToken? token, RepositoryProviderKind provider)
    {
        if (token is not null)
            RefuseWithheldFailure(response, request, token.RepositoryUrl, provider, token.Value);
    }

    public static bool ShouldSendIndexCredentialTo(string? indexUrl, Uri? request) =>
        Uri.TryCreate(indexUrl, UriKind.Absolute, out var index)
        && index.Scheme == Uri.UriSchemeHttps
        && request is { IsAbsoluteUri: true }
        && request.Scheme == Uri.UriSchemeHttps
        && SameAuthority(index, request);

    public static bool ShouldSendRegistryCredentialTo(OciReference registry, Uri request) =>
        registry.Scheme == Uri.UriSchemeHttps
        && request.Scheme == Uri.UriSchemeHttps
        && Uri.TryCreate($"{registry.Scheme}://{registry.Registry}", UriKind.Absolute, out var registryUri)
        && SameAuthority(registryUri, request);

    public static bool ShouldPresentRegistryCredentialToRealm(OciReference registry, Uri realm, Func<string, bool> isHostAllowed) =>
        realm.Scheme == Uri.UriSchemeHttps
        && (registry.Scheme == Uri.UriSchemeHttps
            || isHostAllowed(realm.Host)
            || isHostAllowed($"{realm.Host}:{realm.Port}")
            || (Uri.TryCreate($"{registry.Scheme}://{registry.Registry}", UriKind.Absolute, out var registryUri)
                && string.Equals(registryUri.Host, realm.Host, StringComparison.OrdinalIgnoreCase)));

    public static bool RegistryCredentialCovers(OciReference repository, string registryHost) =>
        string.Equals(repository.Host.Trim(), registryHost.Trim(), StringComparison.OrdinalIgnoreCase);

    public static async Task EnsureCredentialHostCoversAsync(
        ReeveDbContext db, Guid? credentialId, string repositoryAddress, CancellationToken cancellationToken)
    {
        if (credentialId is not Guid id)
            return;

        var storedHost = await db.RepositoryCredentials.AsNoTracking()
            .Where(c => c.Id == id)
            .Select(c => c.Host)
            .FirstOrDefaultAsync(cancellationToken);
        if (storedHost is not null && AttachRefusal(storedHost, repositoryAddress) is { } refusal)
            throw refusal;
    }

    public static RepositoryCredentialAttachRefusedException? AttachRefusal(string storedHost, string repositoryAddress)
    {
        if (!RepositoryCredentialHost.TryParse(storedHost, out var credential))
            return new RepositoryCredentialAttachRefusedException(
                RepositoryCredentialAttachRefusedException.HostUnreadableReason,
                $"The credential's host '{storedHost}' is not a host, a host and port, or an http(s) URL with no path, so it "
                + "cannot be attached. Store the token again as a new credential with a valid host and attach that one.");

        if (!RepositoryCredentialHost.TryOfUrl(repositoryAddress, out var repository)
            && !RepositoryCredentialHost.TryParse(repositoryAddress, out repository))
            return new RepositoryCredentialAttachRefusedException(
                RepositoryCredentialAttachRefusedException.HostMismatchReason,
                $"The credential is stored for {credential.Authority}, and '{repositoryAddress}' names no host it can be matched against.");

        if (credential.Covers(repository))
            return null;

        var portOnly = credential.Host == repository.Host
            ? $" The host matches but the port does not: a credential matches the port as well, so store the token again as a new credential for {repository.Authority}."
            : string.Empty;
        return new RepositoryCredentialAttachRefusedException(
            RepositoryCredentialAttachRefusedException.HostMismatchReason,
            $"The credential is stored for {credential.Authority}, and the repository is on {repository.Authority}. "
            + $"Attach a credential stored for {repository.Authority}.{portOnly}");
    }

    private static bool SameAuthority(Uri expected, Uri actual) =>
        string.Equals(expected.IdnHost, actual.IdnHost, StringComparison.OrdinalIgnoreCase) && expected.Port == actual.Port;

    public static bool ShouldSendCredentialTo(string? repoUrl, string? requestUrl) =>
        ShouldSendCredentialTo(repoUrl, ProviderForHost(repoUrl), requestUrl);

    public static bool ShouldSendCredentialTo(string? repoUrl, RepositoryProviderKind provider, string? requestUrl)
    {
        if (!Uri.TryCreate(repoUrl, UriKind.Absolute, out var repo)
            || !Uri.TryCreate(requestUrl, UriKind.Absolute, out var req)
            || req.Scheme != Uri.UriSchemeHttps)
            return false;

        if (provider == RepositoryProviderKind.GitHub)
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
