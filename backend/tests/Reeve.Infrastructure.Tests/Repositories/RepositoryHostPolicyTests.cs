using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public class RepositoryHostPolicyTests
{
    private static RepositoryHostPolicy Make(params string[] allowed) =>
        new(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = allowed }));

    [Fact]
    public void Public_defaults_are_always_allowed()
    {
        var policy = Make();
        policy.IsAllowed("https://github.com/owner/repo").Should().BeTrue();
        policy.IsAllowed("https://gitlab.com/owner/repo").Should().BeTrue();
    }

    [Fact]
    public void Configured_onprem_host_is_allowed_alongside_defaults()
    {
        var policy = Make("gitlab.mycorp.example");
        policy.IsAllowed("https://gitlab.mycorp.example/group/repo").Should().BeTrue();
        policy.IsAllowed("https://github.com/owner/repo").Should().BeTrue("defaults are retained");
    }

    [Fact]
    public void Unknown_host_is_rejected()
    {
        var policy = Make("gitlab.mycorp.example");
        policy.IsAllowed("https://evil.example/owner/repo").Should().BeFalse();
    }

    [Theory]
    [InlineData("not-a-url")]
    [InlineData("")]
    [InlineData(null)]
    public void Invalid_url_is_rejected(string? url)
    {
        Make().IsAllowed(url).Should().BeFalse();
    }
}
