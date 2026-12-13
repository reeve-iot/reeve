using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class CredentialScopeTests
{
    [Theory]
    [InlineData("gitlab.example.com", "gitlab.example.com")]
    [InlineData("GitLab.Example.COM", "gitlab.example.com")]
    [InlineData("gitlab.example.com:8443", "gitlab.example.com:8443")]
    [InlineData("gitlab.example.com:443", "gitlab.example.com")]
    [InlineData("https://gitlab.example.com", "gitlab.example.com")]
    [InlineData("https://gitlab.example.com/", "gitlab.example.com")]
    [InlineData("HTTPS://gitlab.example.com:443/", "gitlab.example.com")]
    [InlineData("https://gitlab.example.com:8443", "gitlab.example.com:8443")]
    [InlineData("http://gitlab.example.com", "gitlab.example.com")]
    [InlineData("http://gitlab.example.com:8080", "gitlab.example.com:8080")]
    [InlineData("gitlab.example.com/", "gitlab.example.com")]
    [InlineData("10.0.0.5:5000", "10.0.0.5:5000")]
    public void An_accepted_host_normalizes_to_its_authority(string value, string authority)
    {
        CredentialScope.TryParse(value, out var scope).Should().BeTrue();
        scope!.Authority.Should().Be(authority);
        new RepositoryCredential(Guid.NewGuid(), value, "label", "encrypted", Guid.NewGuid(), DateTimeOffset.UnixEpoch)
            .Host.Should().Be(authority);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" gitlab.example.com")]
    [InlineData("gitlab.example.com ")]
    [InlineData("https://gitlab.example.com/acme")]
    [InlineData("https://gitlab.example.com/?x=1")]
    [InlineData("https://gitlab.example.com#top")]
    [InlineData("https://user@gitlab.example.com")]
    [InlineData("user:pass@gitlab.example.com")]
    [InlineData("ftp://gitlab.example.com")]
    [InlineData("gitlab.example.com:0")]
    [InlineData("gitlab.example.com:65536")]
    [InlineData("gitlab.example.com:")]
    [InlineData("*.example.com")]
    [InlineData("-gitlab.example.com")]
    [InlineData("gitlab..example.com")]
    [InlineData("[::1]")]
    [InlineData("gitlab.example.com/acme/project")]
    public void A_host_that_is_not_a_bare_authority_is_refused(string value)
    {
        CredentialScope.TryParse(value, out var scope).Should().BeFalse();
        scope.Should().BeNull();
        var create = () => new RepositoryCredential(Guid.NewGuid(), value, "label", "encrypted", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        create.Should().Throw<InvalidCredentialScopeException>().Which.Reason.Should().Be(InvalidCredentialScopeException.ReasonCode);
    }

    [Theory]
    [InlineData("gitlab.example.com", "https://gitlab.example.com/api/v4/projects/1", true)]
    [InlineData("gitlab.example.com", "https://GITLAB.example.com:443/acme/bp", true)]
    [InlineData("gitlab.example.com:8443", "https://gitlab.example.com:8443/acme/bp", true)]
    [InlineData("gitlab.example.com", "https://gitlab.other.example/acme/bp", false)]
    [InlineData("gitlab.example.com", "https://gitlab.example.com:8443/acme/bp", false)]
    [InlineData("gitlab.example.com:8443", "https://gitlab.example.com/acme/bp", false)]
    [InlineData("gitlab.example.com", "http://gitlab.example.com/acme/bp", false)]
    [InlineData("gitlab.example.com", "https://cdn.gitlab.example.com/acme/bp", false)]
    [InlineData("github.com", "https://github.com/acme/bp", true)]
    [InlineData("github.com", "https://api.github.com/repos/acme/bp/commits/main", true)]
    [InlineData("github.com", "https://raw.githubusercontent.com/acme/bp/main/blueprints.json", true)]
    [InlineData("github.com", "https://codeload.github.com/acme/bp/tar.gz/main", true)]
    [InlineData("raw.githubusercontent.com", "https://api.github.com/repos/acme/bp", true)]
    [InlineData("api.github.com", "https://github.com/acme/bp", true)]
    [InlineData("github.com", "https://github.com.evil.test/acme/bp", false)]
    [InlineData("github.com", "https://objects.githubusercontent.com/release-asset", false)]
    [InlineData("github.com", "https://api.github.com:8443/repos/acme/bp", false)]
    [InlineData("github.com:8443", "https://api.github.com:8443/repos/acme/bp", false)]
    [InlineData("github.com", "http://api.github.com/repos/acme/bp", false)]
    [InlineData("github.com.evil.test", "https://github.com/acme/bp", false)]
    [InlineData("ghcr.io", "https://ghcr.io/v2/acme/plugin/manifests/1.0.0", true)]
    [InlineData("ghcr.io", "https://registry.gitlab.com/v2/acme/plugin/manifests/1.0.0", false)]
    [InlineData("registry.example.com:5000", "https://registry.example.com:5000/v2/ns/p/tags/list", true)]
    [InlineData("registry.example.com:5000", "https://registry.example.com:5001/v2/ns/p/tags/list", false)]
    [InlineData("gitlab.example.com", "https://user@gitlab.example.com/acme/bp", false)]
    public void A_token_is_sent_only_to_an_https_request_on_an_authority_the_scope_covers(string scope, string request, bool sent)
    {
        CredentialScope.Parse(scope).Authorizes(new Uri(request)).Should().Be(sent);
    }
}
