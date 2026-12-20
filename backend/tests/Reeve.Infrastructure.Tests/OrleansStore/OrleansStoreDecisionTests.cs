using AwesomeAssertions;
using Reeve.Infrastructure.OrleansStore;
using Xunit;

namespace Reeve.Infrastructure.Tests.OrleansStore;

public sealed class OrleansStoreDecisionTests
{
    private static readonly StoreVersion Expected = new("10.4.2+store.1");

    public static TheoryData<string> OtherVersions() =>
    [
        "10.4.2+store.0",
        "10.4.2+store.2",
        "10.4.1+store.1",
        "10.5.0+store.1",
        "10.4.2",
        string.Empty,
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_empty_store_is_installed_whoever_else_is_running(bool otherMembersLive)
    {
        OrleansStoreDecision.Decide(null, Expected, otherMembersLive).Should().Be(new OrleansStoreAction.Install());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_store_at_the_expected_version_is_kept_whoever_else_is_running(bool otherMembersLive)
    {
        OrleansStoreDecision.Decide(new StoreVersion("10.4.2+store.1"), Expected, otherMembersLive)
            .Should().Be(new OrleansStoreAction.Keep());
    }

    [Theory]
    [MemberData(nameof(OtherVersions))]
    public void A_store_at_any_other_version_is_recreated_when_nobody_else_runs(string found)
    {
        OrleansStoreDecision.Decide(new StoreVersion(found), Expected, otherMembersLive: false)
            .Should().Be(new OrleansStoreAction.Recreate());
    }

    [Theory]
    [MemberData(nameof(OtherVersions))]
    public void A_store_at_any_other_version_is_refused_while_others_run(string found)
    {
        var action = OrleansStoreDecision.Decide(new StoreVersion(found), Expected, otherMembersLive: true);

        action.Should().BeOfType<OrleansStoreAction.Refuse>()
            .Which.Reason.Should().Contain("take the full stop (stop every replica, then start this build)");
    }

    [Fact]
    public void The_scripts_are_those_of_the_orleans_assembly_in_the_build()
    {
        var loaded = typeof(global::Orleans.Runtime.GrainId).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>()
            .Single().InformationalVersion;
        var leading = System.Text.RegularExpressions.Regex.Match(loaded, @"^\d+\.\d+\.\d+").Value;

        OrleansStoreScripts.Tag.Should().Be(leading, "the embedded scripts are replaced together with the Orleans package");
    }
}
