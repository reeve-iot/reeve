using AwesomeAssertions;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadBoundProviderTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);

    private static WorkloadInstance Row(string workloadId) =>
        WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", workloadId, At);

    [Fact]
    public void A_group_is_bound_to_the_provider_its_deployed_rows_run_on_even_beside_a_row_never_deployed()
    {
        var deployed = Row("controller");
        deployed.SetProvider(KubernetesProvider.Id, At);

        WorkloadBoundProvider.Of([Row("added"), deployed]).Should().Be(KubernetesProvider.Id);
    }

    [Fact]
    public void A_group_never_deployed_has_no_bound_provider()
        => WorkloadBoundProvider.Of([Row("controller")]).Should().BeNull();
}
