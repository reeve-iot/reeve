using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Domain.Applications;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.IntegrationTests.Applications;

[Collection("InfrastructureIntegration")]
public sealed class ApplicationWorkloadLocatorTests
{
    private const string TypeId = "matter-bridge";

    private const string WorkloadId = "matter-bridge";

    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();

    private readonly FakeConfigView<DeploymentState> deployments = new();

    [Fact]
    public async Task Only_the_deployed_applications_row_is_its_current_workload()
    {
        var name = nameof(Only_the_deployed_applications_row_is_its_current_workload);
        var application = await DeployedAsync(name);
        var owned = Row(application.Id);
        var ownerless = Row(Guid.NewGuid());
        rows.GetByWorkloadAsync(application.Id, WorkloadId, Arg.Any<CancellationToken>()).Returns(owned);
        var locator = Locator(name);

        (await locator.IsCurrentAsync(owned.Id, TypeId, WorkloadId, CancellationToken.None)).Should().BeTrue();
        (await locator.IsCurrentAsync(ownerless.Id, TypeId, WorkloadId, CancellationToken.None)).Should().BeFalse();
        locator.Known(TypeId, WorkloadId).Should().BeNull("nothing is remembered before the deployments are loaded");
    }

    [Fact]
    public async Task A_row_of_the_type_is_not_current_while_no_application_of_it_is_deployed()
    {
        var name = nameof(A_row_of_the_type_is_not_current_while_no_application_of_it_is_deployed);
        await using (TestDbContextFactory.Create(name))
        {
        }

        var ownerless = Row(Guid.NewGuid());

        (await Locator(name).IsCurrentAsync(ownerless.Id, TypeId, WorkloadId, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_remembered_deployment_answers_without_the_database_and_follows_a_teardown()
    {
        var application = Guid.NewGuid();
        var owned = Row(application);
        var scopes = Substitute.For<IServiceScopeFactory>();
        var locator = new ApplicationWorkloadLocator(scopes, deployments);
        Remember(application, owned);

        locator.Known(TypeId, WorkloadId).Should().Be(owned.Id);
        (await locator.FindAsync(TypeId, WorkloadId, CancellationToken.None)).Should().Be(owned.Id);
        (await locator.IsCurrentAsync(owned.Id, TypeId, WorkloadId, CancellationToken.None)).Should().BeTrue();

        owned.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, Now);
        Remember(application, owned);

        (await locator.FindAsync(TypeId, WorkloadId, CancellationToken.None)).Should().BeNull();
        locator.Known(TypeId, WorkloadId).Should().BeNull();
        scopes.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_that_memory_does_not_know_yet_is_read_from_the_table()
    {
        var name = nameof(A_row_that_memory_does_not_know_yet_is_read_from_the_table);
        var application = await DeployedAsync(name);
        var owned = Row(application.Id);
        rows.GetByWorkloadAsync(application.Id, WorkloadId, Arg.Any<CancellationToken>()).Returns(owned);
        deployments.Publish(DeploymentStates.Of());

        (await Locator(name).IsCurrentAsync(owned.Id, TypeId, WorkloadId, CancellationToken.None)).Should().BeTrue();
    }

    private void Remember(Guid application, WorkloadInstance row) => deployments.Publish(DeploymentStates.Of(
        applications: [new DeployedApplication(application, TypeId, true, Now)], workloads: [row.Deployed()]));

    private static async Task<WorkloadApplication> DeployedAsync(string name)
    {
        await using var db = TestDbContextFactory.Create(name);
        var application = new WorkloadApplication(
            Guid.NewGuid(), TypeId, "Matter bridge",
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)),
            null, Now);
        db.WorkloadApplications.Add(application);
        await db.SaveChangesAsync();
        return application;
    }

    private WorkloadInstance Row(Guid applicationId)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), applicationId, TypeId, WorkloadId, Now);
        rows.GetByIdAsync(row.Id, Arg.Any<CancellationToken>()).Returns(row);
        return row;
    }

    private ApplicationWorkloadLocator Locator(string name)
    {
        var services = new ServiceCollection()
            .AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(name, ensureFresh: false))
            .AddSingleton(rows)
            .BuildServiceProvider();
        return new ApplicationWorkloadLocator(services.GetRequiredService<IServiceScopeFactory>(), deployments);
    }
}
