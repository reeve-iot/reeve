using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintRepositoryEgressRefusalTests
{
    private static BlueprintRepositoryUrlAdmission Admission(params string[] egressHosts) => new(
        new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())),
        TestEgressAllowlistProvider.GuardWith(new TestAllowlist { AllowedHosts = [.. egressHosts] }),
        Substitute.For<IBlockedEgressRecorder>());

    private static AddBlueprintRepositoryRequest Request(string url) =>
        new("bp", url, "main", "Community", RawUrlTemplate: null);

    [Fact]
    public void A_repository_host_the_egress_allowlist_refuses_is_named_with_the_allowlist()
    {
        var act = () => Admission("gitlab.com").EnsureAdmissible(Request("https://github.com/acme/blueprints"), Guid.NewGuid());

        var refusal = act.Should().Throw<InvalidBlueprintRepositoryUrlException>().Which;
        refusal.Message.Should().Contain("'github.com'").And.Contain("egress allowlist");
        refusal.Message.Should().NotContain("Use github.com");
    }

    [Fact]
    public void A_repository_host_the_egress_allowlist_lets_through_is_admitted()
    {
        var act = () => Admission("github.com").EnsureAdmissible(Request("https://github.com/acme/blueprints"), Guid.NewGuid());

        act.Should().NotThrow();
    }
}
