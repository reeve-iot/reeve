using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class RepositoryCredentialHostTests
{
    [Theory]
    [InlineData("github.com", "github.com")]
    [InlineData("GitLab.Example.org", "gitlab.example.org")]
    [InlineData("  gitlab.example.org  ", "gitlab.example.org")]
    [InlineData("gitlab.example.org:8443", "gitlab.example.org:8443")]
    [InlineData("gitlab.example.org:443", "gitlab.example.org")]
    [InlineData("https://gitlab.example.org", "gitlab.example.org")]
    [InlineData("https://gitlab.example.org/", "gitlab.example.org")]
    [InlineData("HTTPS://GitLab.Example.org:443/", "gitlab.example.org")]
    [InlineData("https://gitlab.example.org:8443", "gitlab.example.org:8443")]
    [InlineData("http://gitlab.example.org", "gitlab.example.org")]
    [InlineData("http://gitlab.example.org:8080/", "gitlab.example.org:8080")]
    [InlineData("registry.example.org:5000", "registry.example.org:5000")]
    [InlineData("localhost", "localhost")]
    public void An_accepted_host_normalizes_to_one_authority(string value, string authority)
    {
        RepositoryCredentialHost.TryParse(value, out var host).Should().BeTrue();
        host.Authority.Should().Be(authority);
        new RepositoryCredential(Guid.NewGuid(), value, "label", "encrypted", Guid.NewGuid(), DateTimeOffset.UnixEpoch)
            .Host.Should().Be(authority);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://gitlab.example.org/acme/repo")]
    [InlineData("gitlab.example.org/")]
    [InlineData("gitlab.example.org/acme")]
    [InlineData("https://gitlab.example.org/?x=1")]
    [InlineData("https://gitlab.example.org#frag")]
    [InlineData("https://user@gitlab.example.org")]
    [InlineData("https://user:pass@gitlab.example.org")]
    [InlineData("ftp://gitlab.example.org")]
    [InlineData("*.example.org")]
    [InlineData("gitlab.example.org.")]
    [InlineData("-gitlab.example.org")]
    [InlineData("gitlab_example.org")]
    [InlineData("gitlab.example.org:0")]
    [InlineData("gitlab.example.org:65536")]
    [InlineData("gitlab.example.org:08443")]
    [InlineData("[::1]")]
    [InlineData("gitlab.example.org gitlab.com")]
    [InlineData("github.com\n")]
    [InlineData("\ngithub.com")]
    public void A_value_that_is_not_a_host_is_refused(string value)
    {
        RepositoryCredentialHost.TryParse(value, out _).Should().BeFalse();
        var create = () => new RepositoryCredential(Guid.NewGuid(), value, "label", "encrypted", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        create.Should().Throw<InvalidRepositoryCredentialHostException>()
            .Which.Reason.Should().Be(InvalidRepositoryCredentialHostException.Code);
    }

    [Theory]
    [InlineData("gitlab.example.org", "https://gitlab.example.org/acme/repo", true)]
    [InlineData("gitlab.example.org:8443", "https://gitlab.example.org:8443/acme/repo", true)]
    [InlineData("https://gitlab.example.org/", "https://gitlab.example.org/acme/repo", true)]
    [InlineData("github.com", "https://github.com/acme/repo", true)]
    [InlineData("github.com", "https://raw.githubusercontent.com/acme/index/main/index.json", true)]
    [InlineData("raw.githubusercontent.com", "https://github.com/acme/repo", true)]
    [InlineData("api.github.com", "https://codeload.github.com/acme/repo", true)]
    [InlineData("gitlab.example.org", "https://gitlab.example.org:8443/acme/repo", false)]
    [InlineData("gitlab.example.org:8443", "https://gitlab.example.org/acme/repo", false)]
    [InlineData("gitlab.example.org", "https://gitlab.other.org/acme/repo", false)]
    [InlineData("github.com", "https://gitlab.com/acme/repo", false)]
    [InlineData("github.com", "https://github.com.evil.test/acme/repo", false)]
    [InlineData("github.com", "https://evil-github.com/acme/repo", false)]
    [InlineData("github.com.evil.test", "https://github.com/acme/repo", false)]
    [InlineData("github.com:8443", "https://raw.githubusercontent.com/acme/repo", false)]
    [InlineData("github.com", "https://ghcr.io/acme/plugin", true)]
    [InlineData("raw.githubusercontent.com", "https://ghcr.io/acme/plugin", true)]
    [InlineData("ghcr.io", "https://github.com/acme/repo", false)]
    [InlineData("github.com", "https://ghcr.io:5000/acme/plugin", false)]
    [InlineData("github.com", "https://registry.example.org/acme/plugin", false)]
    public void A_credential_covers_only_a_repository_on_its_own_authority_or_the_github_family(
        string credentialHost, string repositoryUrl, bool covered)
    {
        RepositoryCredentialHost.TryOfUrl(repositoryUrl, out var repository).Should().BeTrue();

        RepositoryCredentialHost.Parse(credentialHost).Covers(repository).Should().Be(covered);
    }
}
