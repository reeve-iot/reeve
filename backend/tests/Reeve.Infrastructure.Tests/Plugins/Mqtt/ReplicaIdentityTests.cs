using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Mqtt;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class ReplicaIdentityTests
{
    private static ReplicaIdentity Resolve(string? env, string? configured) => new(env, configured);

    [Fact]
    public void Env_replicaId_wins_over_configured()
    {
        Resolve("from-env", "from-config").ReplicaId.Should().Be("from-env");
    }

    [Fact]
    public void Configured_replicaId_used_when_env_absent()
    {
        Resolve(null, "from-config").ReplicaId.Should().Be("from-config");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", "")]
    public void Blank_inputs_are_refused_with_the_setting_to_set(string? env, string? configured)
    {
        var act = () => Resolve(env, configured);

        act.Should().Throw<InvalidOperationException>().WithMessage("*REPLICA_ID*Workflow:Engine:ReplicaId*");
    }
}
