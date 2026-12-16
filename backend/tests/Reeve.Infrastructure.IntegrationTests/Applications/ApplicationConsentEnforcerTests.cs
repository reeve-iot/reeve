using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Domain.Applications;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Providers.Docker;

namespace Reeve.Infrastructure.IntegrationTests.Applications;

[Collection("InfrastructureIntegration")]
public sealed class ApplicationConsentEnforcerTests
{
    private const string TypeId = "matter-bridge";

    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private readonly ApplicationTypeCatalog catalog = new("9.9.9");
    private readonly IWorkloadRequirementsService requirements = Substitute.For<IWorkloadRequirementsService>();
    private readonly IWorkloadLifecycleService lifecycle = Substitute.For<IWorkloadLifecycleService>();
    private readonly IWorkloadInstanceRepository workloadInstances = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IActiveWorkloadIntentProvider activeIntents = Substitute.For<IActiveWorkloadIntentProvider>();
    private readonly IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required;

    public ApplicationConsentEnforcerTests()
    {
        required = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            catalog.Find(TypeId)!.Deployment, null, DockerProvider.Descriptor).Workloads;
        requirements.ForParameterEditAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
            {
                After = required,
                Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
                AddedWorkloadIds = [],
                RemovedWorkloadIds = [],
                Fingerprint = "fingerprint",
            }));
    }

    [Fact]
    public async Task A_stopped_application_is_held()
    {
        var application = Application(TypeId, required);
        application.SetEnabled(false, Now);

        await EnforceAsync(nameof(A_stopped_application_is_held), application);

        await lifecycle.Received(1).SuspendAsync(application.Id, Arg.Any<CancellationToken>());
        await lifecycle.DidNotReceive().ResumeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_application_whose_type_this_build_lacks_is_held()
    {
        var application = Application("no-such-application", required);

        await EnforceAsync(nameof(An_application_whose_type_this_build_lacks_is_held), application);

        await lifecycle.Received(1).SuspendAsync(application.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_deployed_application_its_consent_covers_runs()
    {
        var application = Application(TypeId, required);
        RowsOf(application, deployed: true);

        await EnforceAsync(nameof(A_deployed_application_its_consent_covers_runs), application);

        await lifecycle.Received(1).ResumeAsync(application.Id, Arg.Any<CancellationToken>());
        await lifecycle.DidNotReceive().SuspendAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_deployed_application_that_now_needs_the_host_network_its_consent_lacks_is_held()
    {
        var application = Application(TypeId, new Dictionary<string, WorkloadPrivilegeRequirements>());
        RowsOf(application, deployed: true);

        await EnforceAsync(nameof(A_deployed_application_that_now_needs_the_host_network_its_consent_lacks_is_held), application);

        await lifecycle.Received(1).SuspendAsync(application.Id, Arg.Any<CancellationToken>());
        await lifecycle.DidNotReceive().ResumeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_application_in_the_middle_of_an_update_is_left_alone()
    {
        var application = Application(TypeId, new Dictionary<string, WorkloadPrivilegeRequirements>());
        application.SetEnabled(false, Now);
        activeIntents.GetActiveIntentIdAsync(application.Id, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        await EnforceAsync(nameof(An_application_in_the_middle_of_an_update_is_left_alone), application);

        await lifecycle.DidNotReceive().SuspendAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await lifecycle.DidNotReceive().ResumeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private static WorkloadApplication Application(
        string typeId, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> consented)
        => new(Guid.NewGuid(), typeId, "Matter bridge", new ConsentedDeploymentProfile(consented), null, Now);

    private void RowsOf(WorkloadApplication application, bool deployed)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), application.Id, application.TypeId, "matter-bridge", Now);
        if (deployed)
        {
            row.SetProvider(DockerProvider.Id, Now);
        }

        workloadInstances.ListByPluginInstanceAsync(application.Id, Arg.Any<CancellationToken>()).Returns([row]);
    }

    private async Task EnforceAsync(string testName, WorkloadApplication application)
    {
        await using var db = TestDbContextFactory.Create(testName);
        var enforcer = new ApplicationConsentEnforcer(
            db,
            catalog,
            requirements,
            lifecycle,
            workloadInstances,
            activeIntents,
            NullLogger<ApplicationConsentEnforcer>.Instance);
        await enforcer.EnforceAsync(application, CancellationToken.None);
    }
}
