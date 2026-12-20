using AwesomeAssertions;
using Reeve.Infrastructure.Applications;
using Xunit;

namespace Reeve.Infrastructure.Tests.Applications;

public sealed class PluginPoolReplicasTests
{
    private const string Replicas = "workload.replicas";

    [Fact]
    public void A_plugin_pool_may_ask_for_several_replicas_where_no_other_application_may()
    {
        var values = new Dictionary<string, string?> { [Replicas] = "3" };

        ApplicationParameterRules.Refusal(PluginPoolApplication.TypeId, values).Should().BeNull();
        ApplicationParameterRules.Refusal("matter-bridge", values).Should().Contain($"'{Replicas}'");
    }

    [Fact]
    public void Several_replicas_become_the_workload_replicas_parameter_beside_the_other_parameters()
    {
        var parameters = new Dictionary<string, string?> { ["security.runAsUser"] = "1654" };

        var result = PluginPoolApplication.WithReplicas(parameters, 3);

        result.Should().BeEquivalentTo(new Dictionary<string, string?> { ["security.runAsUser"] = "1654", [Replicas] = "3" });
        parameters.Should().NotContainKey(Replicas, "the request's own parameters are not changed");
    }

    [Fact]
    public void Several_replicas_replace_a_replica_parameter_the_caller_sent()
    {
        var result = PluginPoolApplication.WithReplicas(new Dictionary<string, string?> { [Replicas] = "9" }, 2);

        result![Replicas].Should().Be("2");
    }

    [Fact]
    public void One_replica_leaves_out_the_replica_parameter_so_the_workload_keeps_its_hash()
    {
        var parameters = new Dictionary<string, string?> { ["security.runAsUser"] = "1654" };

        PluginPoolApplication.WithReplicas(parameters, 1).Should().BeSameAs(parameters);
        PluginPoolApplication.WithReplicas(null, 1).Should().BeNull();
    }

    [Fact]
    public void One_replica_removes_a_replica_parameter_a_pool_had_stored()
    {
        var result = PluginPoolApplication.WithReplicas(
            new Dictionary<string, string?> { ["security.runAsUser"] = "1654", [Replicas] = "3" }, 1);

        result.Should().BeEquivalentTo(new Dictionary<string, string?> { ["security.runAsUser"] = "1654" });
    }
}
