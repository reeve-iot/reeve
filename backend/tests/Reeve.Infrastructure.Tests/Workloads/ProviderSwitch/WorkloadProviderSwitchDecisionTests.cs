using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.ProviderSwitch;
using Reeve.Workloads.Abstractions.Contracts;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.ProviderSwitch;

public sealed class WorkloadProviderSwitchDecisionTests
{
    private static readonly WorkloadProviderId Docker = WorkloadProviderId.Parse("docker");
    private static readonly WorkloadProviderId Kubernetes = WorkloadProviderId.Parse("kubernetes");

    [Fact]
    public void A_declared_target_that_differs_from_the_effective_provider_is_pending()
    {
        WorkloadProviderSwitchDecision.PendingTarget(true, "kubernetes", Docker).Should().Be(Kubernetes);
    }

    [Fact]
    public void A_declared_target_equal_to_the_effective_provider_is_not_pending()
    {
        WorkloadProviderSwitchDecision.PendingTarget(true, "docker", Docker).Should().BeNull();
    }

    [Fact]
    public void A_declared_target_is_trimmed_before_it_is_parsed()
    {
        WorkloadProviderSwitchDecision.PendingTarget(true, " kubernetes ", Docker).Should().Be(Kubernetes);
    }

    [Fact]
    public void The_declared_target_is_compared_case_insensitively()
    {
        WorkloadProviderSwitchDecision.PendingTarget(true, "Docker", Docker).Should().BeNull();
    }

    [Fact]
    public void An_empty_effective_provider_counts_as_differing()
    {
        WorkloadProviderSwitchDecision.PendingTarget(true, "kubernetes", default).Should().Be(Kubernetes);
    }

    [Fact]
    public void An_orchestrator_that_is_not_declared_never_holds_a_switch()
    {
        WorkloadProviderSwitchDecision.PendingTarget(false, "kubernetes", Docker).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a provider!")]
    public void A_declaration_without_a_parsable_provider_holds_nothing(string? declared)
    {
        WorkloadProviderSwitchDecision.PendingTarget(true, declared, Docker).Should().BeNull();
        WorkloadProviderSwitchDecision.PendingTarget(true, declared, default).Should().BeNull();
    }
}
