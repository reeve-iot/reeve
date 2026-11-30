using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public class RepositoryAuthorizationTests
{
    [Fact]
    public void GitHub_uses_bearer_authorization()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/");
        RepositoryAuthorization.Apply(req, RepositoryProviderKind.GitHub, "ghp_token");

        req.Headers.Authorization!.Scheme.Should().Be("Bearer");
        req.Headers.Authorization.Parameter.Should().Be("ghp_token");
    }

    [Fact]
    public void GitLab_uses_private_token_header()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://gitlab.com/");
        RepositoryAuthorization.Apply(req, RepositoryProviderKind.GitLab, "glpat_token");

        req.Headers.GetValues("PRIVATE-TOKEN").Should().ContainSingle().Which.Should().Be("glpat_token");
        req.Headers.Authorization.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_token_is_a_no_op(string? token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://gitlab.com/");
        RepositoryAuthorization.Apply(req, RepositoryProviderKind.GitLab, token);

        req.Headers.Contains("PRIVATE-TOKEN").Should().BeFalse();
        req.Headers.Authorization.Should().BeNull();
    }

    [Theory]
    [InlineData("https://github.com/acme/repo", RepositoryProviderKind.GitHub)]
    [InlineData("https://gitlab.com/acme/repo", RepositoryProviderKind.GitLab)]
    [InlineData("https://gitlab.example.org/acme/repo", RepositoryProviderKind.GitLab)]
    [InlineData("https://raw.githubusercontent.com/acme/repo/main/x", RepositoryProviderKind.GitHub)]
    [InlineData("not-a-url", RepositoryProviderKind.GitHub)]
    public void ProviderForHost_infers_scheme_from_host(string url, RepositoryProviderKind expected)
    {
        RepositoryAuthorization.ProviderForHost(url).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://github.com/acme/repo", "https://raw.githubusercontent.com/acme/repo/main/x", true)]
    [InlineData("https://github.com/acme/repo", "https://api.github.com/repos/acme/repo/commits/main", true)]
    [InlineData("https://github.com/acme/repo", "https://codeload.github.com/acme/repo/zip", true)]
    [InlineData("https://github.com/acme/repo", "https://attacker.example/main/x", false)]
    [InlineData("https://gitlab.com/acme/repo", "https://gitlab.com/acme/repo/-/raw/main/x", true)]
    [InlineData("https://gitlab.example.org/acme/repo", "https://gitlab.example.org/acme/repo/-/raw/main/x", true)]
    [InlineData("https://gitlab.com/acme/repo", "https://attacker.example/main/x", false)]
    [InlineData("https://gitlab.com/acme/repo", "https://raw.githubusercontent.com/x", false)]
    [InlineData("https://gitlab.com/acme/repo", "https://gitlab.com/attacker/evil/-/raw/main/x", false)]
    [InlineData("https://gitlab.com/acme/repo", "https://gitlab.com/acme/repo-evil/-/raw/main/x", false)]
    [InlineData("https://gitlab.com/acme/repo", "https://gitlab.com/acme/repo", true)]
    [InlineData("https://gitlab.com/acme/blueprints",
        "https://gitlab.com/api/v4/projects/acme%2Fblueprints/repository/files/reeve-blueprints.json/raw?ref=main", true)]
    [InlineData("https://gitlab.com/acme/blueprints",
        "https://gitlab.com/api/v4/projects/acme%2Fblueprints/repository/commits/main", true)]
    [InlineData("https://gitlab.com/acme/blueprints",
        "https://gitlab.com/api/v4/projects/attacker%2Fevil/repository/files/x/raw?ref=main", false)]
    public void ShouldSendCredentialTo_only_allows_provider_hosts(string repoUrl, string requestUrl, bool expected)
    {
        RepositoryAuthorization.ShouldSendCredentialTo(repoUrl, requestUrl).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://gitlab.example.org/acme/repo", "https://gitlab.example.org/acme/repo/-/raw/main/x", true)]
    [InlineData("https://gitlab.example.org/acme/repo", "http://gitlab.example.org/acme/repo/-/raw/main/x", false)]
    [InlineData("https://gitlab.example.org/acme/repo", "http://gitlab.example.org/api/v4/projects/acme%2Frepo/releases", false)]
    [InlineData("https://github.com/acme/repo", "https://raw.githubusercontent.com/acme/repo/main/x", true)]
    [InlineData("https://github.com/acme/repo", "http://raw.githubusercontent.com/acme/repo/main/x", false)]
    public void A_credential_travels_only_over_https(string repoUrl, string requestUrl, bool expected)
    {
        RepositoryAuthorization.ShouldSendCredentialTo(repoUrl, requestUrl).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://gitlab.example.org/acme/repo", true)]
    [InlineData("https://gitlab.example.org/acme/repo.git", true)]
    [InlineData("https://gitlab.example.org", false)]
    [InlineData("https://gitlab.example.org/", false)]
    [InlineData("https://gitlab.example.org/.git", false)]
    public void A_gitlab_repository_without_a_project_path_never_sends_its_credential(string repoUrl, bool expected)
    {
        RepositoryAuthorization.ShouldSendCredentialTo(repoUrl, "https://gitlab.example.org/acme/repo/-/raw/main/x")
            .Should().Be(expected);
        RepositoryAuthorization.ShouldSendCredentialTo(repoUrl, "https://gitlab.example.org/api/v4/projects/acme%2Frepo/releases")
            .Should().Be(expected);
    }

    [Theory]
    [InlineData("https://gitlab.example.org/api/v4/projects/acme%2Frepo/releases", true)]
    [InlineData("https://gitlab.example.org/api/v4/projects/acme%2Frepo", true)]
    [InlineData("https://gitlab.example.org/api/v4/projects/acme%2Frepo?ref=main", true)]
    [InlineData("https://gitlab.example.org/attacker/evil/-/raw/main/x?next=/api/v4/projects/acme%2Frepo/x", false)]
    [InlineData("https://gitlab.example.org/attacker/api/v4/projects/acme%2Frepo/releases", false)]
    [InlineData("https://gitlab.example.org/api/v4/projects/acme%2Frepo-evil/releases", false)]
    [InlineData("https://gitlab.example.org/api/v4/projects/acme%2Frepo%2F..%2Fevil/releases", false)]
    [InlineData("https://gitlab.example.org/api/v4/projects/acme/releases", false)]
    [InlineData("https://gitlab.example.org/acme/repo-evil/-/raw/main/x", false)]
    [InlineData("https://gitlab.example.org/acme/repo/%2e%2e/%2e%2e/attacker/evil/-/raw/main/x", false)]
    public void A_gitlab_request_is_matched_on_its_path_and_whole_project_segments(string requestUrl, bool expected)
    {
        RepositoryAuthorization.ShouldSendCredentialTo("https://gitlab.example.org/acme/repo", requestUrl).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://gitlab.example.org/acme/repo", "https://gitlab.example.org:8443/acme/repo/-/raw/main/x", false)]
    [InlineData("https://gitlab.example.org:8443/acme/repo", "https://gitlab.example.org:8443/acme/repo/-/raw/main/x", true)]
    [InlineData("https://gitlab.example.org:8443/acme/repo", "https://gitlab.example.org/acme/repo/-/raw/main/x", false)]
    [InlineData("https://gitlab.example.org/acme/repo/-/tree/main", "https://gitlab.example.org/api/v4/projects/acme%2Frepo/releases", true)]
    [InlineData("https://gitlab.example.org/acme/repo/-/tree/main", "https://gitlab.example.org/acme/repo/-/raw/main/x", true)]
    [InlineData("https://gitlab.example.org/acme/repo/-/tree/main", "https://gitlab.example.org/api/v4/projects/acme%2Frepo%2F-%2Ftree%2Fmain/releases", false)]
    public void A_gitlab_credential_stays_on_the_repository_port_and_project(string repoUrl, string requestUrl, bool expected)
    {
        RepositoryAuthorization.ShouldSendCredentialTo(repoUrl, requestUrl).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://gitlab.example.org/acme/repo", true)]
    [InlineData("https://gitlab.example.org/group/sub/repo.git", true)]
    [InlineData("https://gitlab.example.org", false)]
    [InlineData("https://gitlab.example.org/", false)]
    [InlineData("http://gitlab.example.org/acme/repo", false)]
    [InlineData("https://github.com/acme/repo", true)]
    [InlineData("not-a-url", false)]
    public void A_credential_can_be_scoped_only_to_a_repository_url_that_names_its_project(string repoUrl, bool expected)
    {
        RepositoryAuthorization.CredentialCanBeScopedTo(repoUrl).Should().Be(expected);
    }
}
