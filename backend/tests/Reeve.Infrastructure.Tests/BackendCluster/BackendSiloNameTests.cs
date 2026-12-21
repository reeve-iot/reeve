using AwesomeAssertions;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendSiloNameTests
{
    [Theory]
    [InlineData("1.2.3+abc", "reeve-backend-0")]
    [InlineData("1.2.3", "rack/a")]
    public void The_build_and_the_replica_id_are_read_back_from_the_name(string build, string replicaId)
    {
        var name = new BackendSiloName(build, replicaId);

        BackendSiloName.Parse(name.Format()).Should().Be(name);
    }

    [Theory]
    [InlineData("backend-replica-0")]
    [InlineData("backend/1.2.3")]
    public void A_name_of_another_form_names_no_replica(string siloName) =>
        BackendSiloName.Parse(siloName).Should().BeNull();

    [Fact]
    public void A_name_that_does_not_fit_the_membership_table_is_refused_naming_the_setting()
    {
        var format = () => new BackendSiloName("1.2.3", new string('r', BackendSiloName.MaxLength)).Format();

        format.Should().Throw<InvalidOperationException>().WithMessage("*REPLICA_ID*");
    }
}
