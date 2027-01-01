using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Domain.Applications;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.IntegrationTests.Changes;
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
    private readonly ErrorLogger logger = new();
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

    [Fact]
    public async Task One_application_that_cannot_be_judged_is_named_in_an_error_and_the_others_are_still_judged()
    {
        var name = nameof(One_application_that_cannot_be_judged_is_named_in_an_error_and_the_others_are_still_judged);
        var broken = Application(TypeId, required, new Guid("00000000-0000-0000-0000-000000000001"));
        var sound = Application(TypeId, required, new Guid("00000000-0000-0000-0000-000000000002"));
        RowsOf(broken, deployed: true);
        RowsOf(sound, deployed: true);
        await SaveAsync(name, broken, sound);
        var resumed = new List<Guid>();
        await using var services = Services(name, () =>
        {
            var failed = false;
            var scoped = Substitute.For<IWorkloadLifecycleService>();
            scoped.ResumeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                failed |= call.Arg<Guid>() == broken.Id;
                if (failed)
                {
                    return Task.FromException(new InvalidOperationException("the row cannot be saved"));
                }

                resumed.Add(call.Arg<Guid>());
                return Task.CompletedTask;
            });
            return scoped;
        });
        await using var scope = services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IApplicationConsentEnforcer>().EnforceAllAsync(CancellationToken.None);

        resumed.Should().Equal(sound.Id);
        logger.Errors.Should().ContainSingle().Which.Should().Contain(broken.DisplayName).And.Contain(broken.Id.ToString());
    }

    [Fact]
    public async Task An_application_stopped_after_the_list_was_read_is_not_resumed()
    {
        var name = nameof(An_application_stopped_after_the_list_was_read_is_not_resumed);
        var first = Application(TypeId, required, new Guid("00000000-0000-0000-0000-000000000001"));
        var stoppedMeanwhile = Application(TypeId, required, new Guid("00000000-0000-0000-0000-000000000002"));
        RowsOf(first, deployed: true);
        RowsOf(stoppedMeanwhile, deployed: true);
        await SaveAsync(name, first, stoppedMeanwhile);
        lifecycle.ResumeAsync(first.Id, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await using var peer = TestDbContextFactory.Create(name, ensureFresh: false, ensureCreated: false);
            (await peer.WorkloadApplications.SingleAsync(stored => stored.Id == stoppedMeanwhile.Id)).SetEnabled(false, Now);
            await peer.SaveChangesAsync();
        });

        await EnforceAllAsync(name);

        await lifecycle.DidNotReceive().ResumeAsync(stoppedMeanwhile.Id, Arg.Any<CancellationToken>());
        await lifecycle.Received(1).SuspendAsync(stoppedMeanwhile.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_application_whose_record_cannot_be_read_is_named_in_an_error_and_the_others_are_still_judged()
    {
        var name = nameof(An_application_whose_record_cannot_be_read_is_named_in_an_error_and_the_others_are_still_judged);
        var unreadable = Application(TypeId, required, new Guid("00000000-0000-0000-0000-000000000001"));
        var sound = Application(TypeId, required, new Guid("00000000-0000-0000-0000-000000000002"));
        RowsOf(unreadable, deployed: true);
        RowsOf(sound, deployed: true);
        await SaveAsync(name, unreadable, sound);
        await using (var db = TestDbContextFactory.Create(name, ensureFresh: false, ensureCreated: false))
        {
            var record = """{"workloads":{"matter-bridge":{"kind":"NoSuchKind"}}}""";
            await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
                $"UPDATE core.workload_applications SET consented_profile_json = {record}::jsonb WHERE \"Id\" = {unreadable.Id}"));
        }

        await EnforceAllAsync(name);

        await lifecycle.Received(1).ResumeAsync(sound.Id, Arg.Any<CancellationToken>());
        await lifecycle.DidNotReceive().ResumeAsync(unreadable.Id, Arg.Any<CancellationToken>());
        await lifecycle.DidNotReceive().SuspendAsync(unreadable.Id, Arg.Any<CancellationToken>());
        logger.Errors.Should().ContainSingle().Which.Should().Contain(unreadable.DisplayName).And.Contain(unreadable.Id.ToString());
    }

    [Fact]
    public async Task An_application_that_is_gone_is_skipped()
    {
        var name = nameof(An_application_that_is_gone_is_skipped);
        await SaveAsync(name);
        await using var services = Services(name, () => lifecycle);
        await using var scope = services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IApplicationConsentEnforcer>()
            .EnforceAsync(Guid.NewGuid(), CancellationToken.None);

        lifecycle.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_lost_write_race_is_retried()
    {
        var name = nameof(A_lost_write_race_is_retried);
        var application = Application(TypeId, required);
        var rowId = RowsOf(application, deployed: true);
        lifecycle.ResumeAsync(application.Id, Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromException(new WorkloadConcurrencyConflictException("lost race") { EntityId = rowId }),
            _ => Task.CompletedTask);

        await EnforceAsync(name, application);

        await lifecycle.Received(2).ResumeAsync(application.Id, Arg.Any<CancellationToken>());
        await workloadInstances.Received(1).ReloadAsync(rowId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_retry_after_a_lost_race_holds_an_application_stopped_meanwhile()
    {
        var name = nameof(A_retry_after_a_lost_race_holds_an_application_stopped_meanwhile);
        var application = Application(TypeId, required);
        var rowId = RowsOf(application, deployed: true);
        lifecycle.ResumeAsync(application.Id, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await using var peer = TestDbContextFactory.Create(name, ensureFresh: false, ensureCreated: false);
            (await peer.WorkloadApplications.SingleAsync(stored => stored.Id == application.Id)).SetEnabled(false, Now);
            await peer.SaveChangesAsync();
            throw new WorkloadConcurrencyConflictException("lost race") { EntityId = rowId };
        });

        await EnforceAsync(name, application);

        await lifecycle.Received(1).ResumeAsync(application.Id, Arg.Any<CancellationToken>());
        await lifecycle.Received(1).SuspendAsync(application.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cancellation_at_shutdown_propagates_and_is_no_error_of_the_application()
    {
        var name = nameof(Cancellation_at_shutdown_propagates_and_is_no_error_of_the_application);
        var application = Application(TypeId, required);
        RowsOf(application, deployed: true);
        await SaveAsync(name, application);
        using var stopping = new CancellationTokenSource();
        lifecycle.ResumeAsync(application.Id, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await stopping.CancelAsync();
            stopping.Token.ThrowIfCancellationRequested();
        });
        await using var services = Services(name, () => lifecycle);
        await using var scope = services.CreateAsyncScope();
        var enforcer = scope.ServiceProvider.GetRequiredService<IApplicationConsentEnforcer>();

        var enforce = () => enforcer.EnforceAllAsync(stopping.Token);

        await enforce.Should().ThrowAsync<OperationCanceledException>();
        logger.Errors.Should().BeEmpty();
    }

    private static WorkloadApplication Application(
        string typeId, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> consented, Guid? id = null)
        => new(id ?? Guid.NewGuid(), typeId, "Matter bridge", new ConsentedDeploymentProfile(consented), null, Now);

    private Guid RowsOf(WorkloadApplication application, bool deployed)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), application.Id, application.TypeId, "matter-bridge", Now);
        if (deployed)
        {
            row.SetProvider(DockerProvider.Id, Now);
        }

        workloadInstances.ListByPluginInstanceAsync(application.Id, Arg.Any<CancellationToken>()).Returns([row]);
        return row.Id;
    }

    private static async Task SaveAsync(string testName, params WorkloadApplication[] applications)
    {
        await using var db = TestDbContextFactory.Create(testName);
        db.WorkloadApplications.AddRange(applications);
        await db.SaveChangesAsync();
    }

    private ServiceProvider Services(string testName, Func<IWorkloadLifecycleService> scopedLifecycle)
        => new ServiceCollection()
            .AddScoped(_ => TestDbContextFactory.Create(testName, ensureFresh: false, ensureCreated: false))
            .AddScoped<IApplicationConsentEnforcer>(provider => new ApplicationConsentEnforcer(
                provider.GetRequiredService<ReeveDbContext>(),
                catalog,
                requirements,
                scopedLifecycle(),
                workloadInstances,
                activeIntents,
                provider.GetRequiredService<IServiceScopeFactory>(),
                logger))
            .BuildServiceProvider();

    private async Task EnforceAllAsync(string testName)
    {
        await using var services = Services(testName, () => lifecycle);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IApplicationConsentEnforcer>().EnforceAllAsync(CancellationToken.None);
    }

    private async Task EnforceAsync(string testName, WorkloadApplication application)
    {
        await SaveAsync(testName, application);
        await using var services = Services(testName, () => lifecycle);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IApplicationConsentEnforcer>()
            .EnforceAsync(application.Id, CancellationToken.None);
    }

    private sealed class ErrorLogger : ILogger<ApplicationConsentEnforcer>
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
        }
    }
}
