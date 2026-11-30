using NSubstitute;
using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

public sealed class WorkloadSettingsSubmissionTests
{
    private readonly IWorkloadOrchestratorSettingsRules rules = Rules();

    private static WorkloadOrchestratorSettings StoredWithUrls() =>
        GatewayUrlsInDocument.With(Installation(), new GatewaySettingsRow("ws://docker", null, null, "ws://manual"));

    [Fact]
    public void A_masked_token_means_keep_the_stored_one()
    {
        var submitted = Doc(
            """{"providers":{"docker":{"registryCredentials":[{"hostPattern":"registry.test","username":"deploy","token":"***"}]}}}""");

        var prepared = WorkloadSettingsSubmission.Prepare(rules, submitted, StoredWithUrls());

        Entry(prepared, DockerProvider.Id)["registryCredentials"]![0]!["token"]!.GetValue<string>().Should().Be(DockerToken);
    }

    [Fact]
    public void A_masked_token_with_nothing_stored_to_keep_is_refused_as_a_bad_request()
    {
        var submitted = Doc(
            """{"providers":{"docker":{"registryCredentials":[{"hostPattern":"unknown.test","username":"u","token":"***"}]}}}""");

        var act = () => WorkloadSettingsSubmission.Prepare(rules, submitted, StoredWithUrls());

        act.Should().Throw<ArgumentException>().WithMessage("*unknown.test*");
    }

    [Fact]
    public void A_new_token_replaces_the_stored_one()
    {
        var submitted = Doc(
            """{"providers":{"docker":{"registryCredentials":[{"hostPattern":"registry.test","username":"deploy","token":"rotated-token"}]}}}""");

        var prepared = Entry(WorkloadSettingsSubmission.Prepare(rules, submitted, StoredWithUrls()), DockerProvider.Id);

        prepared["registryCredentials"]![0]!["token"]!.GetValue<string>().Should().Be("rotated-token");
    }

    [Fact]
    public void An_invalid_document_is_refused_with_a_message_naming_the_field()
    {
        var submitted = Doc(
            """{"providers":{"docker":{"registryCredentials":[{"hostPattern":"","username":"u","token":"t"}]}},"mirrors":[{"matchRegistry":"","mirrorRegistry":"m"}]}""");

        var act = () => WorkloadSettingsSubmission.Prepare(rules, submitted, StoredWithUrls());

        act.Should().Throw<ArgumentException>()
            .Where(e => e.Message.Contains("registryCredentials[0].hostPattern") && e.Message.Contains("mirrors[0].matchRegistry"));
    }

    [Fact]
    public void A_provider_that_is_not_compiled_in_cannot_be_selected()
    {
        var act = () => WorkloadSettingsSubmission.Prepare(rules, Doc("""{"provider":"nginx"}"""), StoredWithUrls());

        act.Should().Throw<ArgumentException>().WithMessage("*nginx*");
    }

    [Fact]
    public void The_stored_gateway_urls_survive_a_submission_that_carries_none()
    {
        var prepared = WorkloadSettingsSubmission.Prepare(rules, Doc("""{"provider":"manual"}"""), StoredWithUrls());

        GatewayUrlsInDocument.Read(prepared).Should().Be(new GatewaySettingsRow("ws://docker", null, null, "ws://manual"));
        prepared.Provider.Should().Be(Reeve.Workloads.Providers.Manual.ManualProvider.Id);
    }

    [Fact]
    public void The_pause_and_the_other_fields_are_the_submitted_ones()
    {
        var prepared = WorkloadSettingsSubmission.Prepare(
            rules, Doc("""{"reconciliationPaused":true,"allowUnpinnedImages":true}"""), Installation(paused: false));

        prepared.ReconciliationPaused.Should().BeTrue();
        prepared.AllowUnpinnedImages.Should().BeTrue();
        prepared.ConfiguredProviders.Should().BeNull("the database source configures every compiled-in provider");
    }

    [Fact]
    public void Every_validation_problem_is_reported_in_one_message()
    {
        var stub = NSubstitute.Substitute.For<IWorkloadOrchestratorSettingsRules>();
        stub.ResolveMasked(default!, default!).ReturnsForAnyArgs(call => call.ArgAt<WorkloadOrchestratorSettings>(0));
        stub.Validate(default!).ReturnsForAnyArgs([new WorkloadSettingsProblem("first problem."), new WorkloadSettingsProblem("second problem.")]);

        var act = () => WorkloadSettingsSubmission.Prepare(stub, new WorkloadOrchestratorSettings(), new WorkloadOrchestratorSettings());

        act.Should().Throw<WorkloadOrchestratorSettingsValidationException>().WithMessage("first problem. second problem.");
    }
}
