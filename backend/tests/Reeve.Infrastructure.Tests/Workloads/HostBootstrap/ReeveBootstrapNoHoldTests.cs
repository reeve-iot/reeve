using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Rendering;
using Reeve.Workloads.Core;
using Reeve.Workloads.Core.Update;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostBootstrap.ReeveBootstrapComposition;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class ReeveBootstrapNoHoldTests
{
    public static TheoryData<string> Providers() => new(DockerProvider.Id.Value, KubernetesProvider.Id.Value, ManualProvider.Id.Value);

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task The_reconcile_inputs_are_declared(string provider)
    {
        using var composition = await BuildAsync(Row(provider));

        foreach (var id in new[] { ControllerId, BridgeId })
        {
            var answer = await composition.InputsAsync(id);

            answer.Refusal.Should().BeNull();
            answer.Inputs.Should().NotBeNull();
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task The_planner_builds_an_update_plan(string provider)
    {
        using var composition = await BuildAsync(Row(provider));

        var plan = await composition.Invoking(c => c.PlanAsync()).Should().NotThrowAsync();

        plan.Subject.Workloads.Select(w => w.WorkloadId).Should().BeEquivalentTo("controller", "bridge");
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task The_artifact_render_succeeds_under_a_valid_manual_url(string provider)
    {
        using var composition = await BuildAsync(Row(provider));

        var result = await composition.RenderAsync(ControllerId);

        result.Outcome.Should().Be(WorkloadArtifactRenderOutcome.Success, result.Error);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task One_reconcile_pass_applies_the_spec(string provider)
    {
        using var composition = await BuildAsync(Row(provider));

        var outcome = await composition.ReconcileAsync(ControllerId);

        outcome.Reason.Should().NotBe(WorkloadReconcileReason.HostRefusedBootstrap, outcome.Message);
        composition.ProviderFor(WorkloadProviderId.Parse(provider)).LastAppliedSpec(ControllerId).Should().NotBeNull();
    }

    [Fact]
    public async Task A_manual_effective_instance_with_no_url_is_applied_with_a_null_gateway_not_held()
    {
        using var composition = await BuildAsync(Row(ManualProvider.Id.Value, manualUrl: null));

        (await composition.InputsAsync(ControllerId)).Refusal.Should().BeNull();
        var outcome = await composition.ReconcileAsync(ControllerId);

        outcome.Reason.Should().NotBe(WorkloadReconcileReason.HostRefusedBootstrap, outcome.Message);
        var applied = composition.ProviderFor(ManualProvider.Id).LastAppliedSpec(ControllerId)!;
        applied.Env.Should().ContainSingle(e => e.Name == "REEVE_GATEWAY_URL")
            .Which.Should().Match<ResolvedEnvVar>(e => e.Kind == ResolvedEnvKind.Literal && e.Value == null);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData(null)]
    public async Task An_invalid_manual_url_refuses_the_whole_artifact_render_but_not_the_runtime(string? url)
    {
        using var composition = await BuildAsync(Row(DockerProvider.Id.Value, url));

        var render = await composition.RenderAsync(ControllerId);
        var runtime = await composition.InputsAsync(ControllerId);

        render.Outcome.Should().Be(WorkloadArtifactRenderOutcome.HostRefused);
        render.Error.Should().Be(ExternalGatewayUrlValidation.Validate(url).FirstError);
        runtime.Refusal.Should().BeNull();
    }

    [Fact]
    public async Task An_invalid_manual_url_aborts_a_takeover()
    {
        using var composition = await BuildAsync(Row(KubernetesProvider.Id.Value, "not a url"));
        var takeover = new WorkloadArtifactTakeoverRenderer(
            composition.Services.GetRequiredService<IWorkloadArtifactService>(),
            composition.Services.GetRequiredService<IWorkloadArtifactRendererRegistry>(),
            composition.Services.GetRequiredService<IWorkloadAuditSink>(),
            NullLogger<WorkloadArtifactTakeoverRenderer>.Instance);

        var act = async () => await takeover.RenderTakeoverAsync(await composition.InstanceAsync(ControllerId));

        await act.Should().ThrowAsync<WorkloadSwitchTakeoverRenderException>();
        composition.Renderers.Specs.Should().BeEmpty();
    }

    [Theory]
    [InlineData("docker")]
    [InlineData("kubernetes")]
    public async Task The_api_schema_env_is_forced_on_both_sides_of_an_update_plan(string provider)
    {
        using var composition = await BuildAsync(Row(provider));

        var plan = await composition.PlanAsync();

        var controller = plan.Workloads.Single(w => w.WorkloadId == "controller");
        var bridge = plan.Workloads.Single(w => w.WorkloadId == "bridge");
        ApiSchemaOf(controller.TargetSpec).Should().Be("3");
        ApiSchemaOf(controller.PreviousSpec!).Should().Be("3");
        bridge.TargetSpec.Env.Should().NotContain(e => e.Name == ReeveHostEnv.ApiSchemaEnv);
        bridge.PreviousSpec!.Env.Should().NotContain(e => e.Name == ReeveHostEnv.ApiSchemaEnv);
    }

    [Theory]
    [InlineData("docker")]
    [InlineData("kubernetes")]
    public async Task The_api_schema_env_is_forced_on_both_audiences(string provider)
    {
        using var composition = await BuildAsync(Row(provider));

        await composition.ReconcileAsync(ControllerId);
        await composition.RenderAsync(ControllerId);

        ApiSchemaOf(composition.ProviderFor(WorkloadProviderId.Parse(provider)).LastAppliedSpec(ControllerId)!)
            .Should().Be("3");
        ApiSchemaOf(composition.Renderers.Specs.Single(s => s.WorkloadId == "controller")).Should().Be("3");
    }

    [Fact]
    public async Task A_workload_host_reference_renders_a_null_literal()
    {
        using var composition = await BuildAsync(Row(DockerProvider.Id.Value));

        await composition.ReconcileAsync(ControllerId);

        composition.ProviderFor(DockerProvider.Id).LastAppliedSpec(ControllerId)!.Env
            .Should().ContainSingle(e => e.Name == "BRIDGE_HOST")
            .Which.Should().Match<ResolvedEnvVar>(e => e.Kind == ResolvedEnvKind.Literal && e.Value == null);
    }

    [Theory]
    [InlineData(ReeveBootstrapValueProvider.InstanceIdKey)]
    [InlineData(ReeveBootstrapValueProvider.SpecHashKey)]
    public async Task A_source_answering_a_library_key_holds_the_instance(string key)
    {
        using var composition = await BuildAsync(
            Row(DockerProvider.Id.Value),
            services => services.AddScoped<IWorkloadHostBootstrapSource>(sp => new AnsweringLibraryKey(
                ActivatorUtilities.CreateInstance<ReeveWorkloadHostBootstrapSource>(sp), key)));

        (await composition.InputsAsync(ControllerId)).Refusal.Should().NotBeNull();
        await composition.Invoking(c => c.PlanAsync()).Should().ThrowAsync<WorkloadHostRefusedException>();
        (await composition.RenderAsync(ControllerId)).Outcome.Should().Be(WorkloadArtifactRenderOutcome.HostRefused);
        (await composition.ReconcileAsync(ControllerId)).Reason.Should().Be(WorkloadReconcileReason.HostRefusedBootstrap);
    }

    private static string? ApiSchemaOf(WorkloadDesiredSpec spec)
        => spec.Env.SingleOrDefault(e => e.Name == ReeveHostEnv.ApiSchemaEnv)?.Value;

    private sealed class AnsweringLibraryKey(IWorkloadHostBootstrapSource inner, string key) : IWorkloadHostBootstrapSource
    {
        public async Task<WorkloadHostBootstrapResult> GetAsync(
            WorkloadHostBootstrapRequest request, CancellationToken cancellationToken = default)
        {
            var answer = await inner.GetAsync(request, cancellationToken);
            return answer with
            {
                Values = new Dictionary<string, BootstrapValue>(answer.Values, StringComparer.Ordinal)
                {
                    [key] = BootstrapValue.Literal("host"),
                },
            };
        }
    }
}
