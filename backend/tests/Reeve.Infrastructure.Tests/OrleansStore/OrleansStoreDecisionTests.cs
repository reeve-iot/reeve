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

    [Fact]
    public void An_empty_store_is_installed()
    {
        OrleansStoreDecision.Decide(null, Expected).Should().Be(OrleansStoreAction.Install);
    }

    [Fact]
    public void A_store_at_the_expected_version_is_kept()
    {
        OrleansStoreDecision.Decide(new StoreVersion("10.4.2+store.1"), Expected).Should().Be(OrleansStoreAction.Keep);
    }

    [Theory]
    [MemberData(nameof(OtherVersions))]
    public void A_store_at_any_other_version_is_recreated(string found)
    {
        OrleansStoreDecision.Decide(new StoreVersion(found), Expected).Should().Be(OrleansStoreAction.Recreate);
    }

    [Fact]
    public void The_current_version_names_the_orleans_package_and_the_store_revision()
    {
        StoreVersion.Current.Value.Should().EndWith($"+store.{StoreVersion.Revision}");
        StoreVersion.Current.Value.Should().NotStartWith("+");
    }
}
