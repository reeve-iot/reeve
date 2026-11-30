using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class WorkflowEngineWiringTests
{
    private static ReeveWorkflow.Core.Model.WorkflowSuspensionKind[] KindsThisHostParks { get; } =
        Enum.GetValues<ReeveWorkflow.Core.Model.WorkflowSuspensionKind>();

    [Fact]
    public void A_deployment_that_asked_for_no_container_ceiling_gets_none()
    {
        Ceiling(configured: null).Should().BeNull(
            "the engine cannot size a container's body, so an unasked-for deadline cuts a branch between "
            + "opening a valve and closing it");
    }

    [Fact]
    public void A_deployment_that_asked_for_a_container_ceiling_gets_the_number_it_asked_for()
    {
        Ceiling(configured: "45").Should().Be(45);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("86401")]
    public void A_ceiling_outside_the_range_stops_startup_with_a_message_that_names_the_key(string configured)
    {
        var act = () => Ceiling(configured);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Workflow:Engine:ContainerTimeoutSeconds");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void Auditing_a_transition_is_off_unless_the_deployment_asked_for_it(string? configured, bool expected)
    {
        AuditTransitions(configured).Should().Be(expected);
    }

    [Fact]
    public void A_deployment_that_says_nothing_claims_a_fire_for_the_hosts_window_and_not_the_packages()
    {
        DedupWindow(configured: null).Should().Be(
            TimeSpan.FromSeconds(new WorkflowOptions().Engine.FireDedupWindowSeconds),
            "the package's longer window swallows a genuine repeat the host's documented one admits");
    }

    [Fact]
    public void A_deployment_that_set_a_dedup_window_claims_a_fire_for_that_long()
    {
        DedupWindow(configured: "2").Should().Be(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("Workflow:Engine:FireDedupWindowSeconds", "0")]
    [InlineData("Workflow:Engine:FireDedupWindowSeconds", "301")]
    [InlineData("Workflow:Engine:ResumeIntervalSeconds", "0")]
    [InlineData("Workflow:Engine:ResumeIntervalSeconds", "3601")]
    [InlineData("Workflow:Engine:ResumeMaxBatch", "0")]
    [InlineData("Workflow:Engine:ResumeMaxBatch", "1001")]
    [InlineData("Workflow:Engine:CancellationPollSeconds", "0")]
    [InlineData("Workflow:Engine:CancellationPollSeconds", "3601")]
    [InlineData("Workflow:Engine:DurableSleepParkWhenAtLeastSeconds", "0")]
    [InlineData("Workflow:Engine:DurableSleepParkWhenAtLeastSeconds", "86401")]
    [InlineData("Workflow:Engine:RefusedReplayGiveUpAfterSeconds", "59")]
    [InlineData("Workflow:Engine:RefusedReplayGiveUpAfterSeconds", "86401")]
    public void An_engine_interval_outside_its_range_stops_startup_with_a_message_that_names_the_key(
        string key, string configured)
    {
        var act = () => Registered(key, configured);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(key);
    }

    [Fact]
    public void A_replica_id_past_the_column_it_is_written_to_stops_startup_naming_the_setting()
    {
        var act = () => Registered("Workflow:Engine:ReplicaId", new string('r', 101));

        act.Should().Throw<InvalidOperationException>().Which.Message
            .Should().Contain("Workflow:Engine:ReplicaId").And.Contain("101").And.Contain("100");
    }

    [Fact]
    public void A_replica_id_exactly_as_wide_as_its_column_is_taken()
    {
        Registered("Workflow:Engine:ReplicaId", new string('r', 100));
    }

    [Fact]
    public async Task The_journal_reconcile_is_registered_as_a_unit_kind_and_ticks()
    {
        var services = Registered("Workflow:JournalReconcileIntervalSeconds", "1");
        services.AddSingleton<Reeve.Application.Automations.IWorkflowExecutionNotifier>(new StubNotifier());
        var passes = 0;
        var store = Substitute.For<Reeve.Application.Workflows.IStrandedJournalEntryStore>();
        store.FindStrandedAsync(default, default).ReturnsForAnyArgs(_ =>
        {
            Interlocked.Increment(ref passes);
            return Task.FromResult<IReadOnlyList<Reeve.Application.Workflows.StrandedJournalEntry>>([]);
        });
        services.AddSingleton(store);
        await using var provider = services.BuildServiceProvider();

        services.Should().ContainSingle(d => d.ImplementationInstance is ReeveUnitKind
            && ((ReeveUnitKind)d.ImplementationInstance).Kind == WorkflowJournalReconcileOwnedUnit.Key
            && ((ReeveUnitKind)d.ImplementationInstance).Unit == typeof(WorkflowJournalReconcileOwnedUnit));
        provider.GetRequiredService<ReeveUnit<WorkflowJournalReconcileOwnedUnit>>().Should().BeAssignableTo<Reeve.Cluster.IOwnedUnit>();
        var unit = ActivatorUtilities.CreateInstance<WorkflowJournalReconcileOwnedUnit>(provider);

        WorkflowJournalReconcileOwnedUnit.IntervalFor(
                provider.GetRequiredService<IOptions<WorkflowOptions>>().Value)
            .Should().Be(TimeSpan.FromSeconds(1));

        await unit.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (Volatile.Read(ref passes) < 4 && DateTime.UtcNow < deadline) await Task.Delay(100);
        }
        finally
        {
            await unit.StopAsync(CancellationToken.None);
        }

        passes.Should().BeGreaterThanOrEqualTo(4, "a one-second interval sweeps again every second");
    }

    [Fact]
    public void A_deployment_that_did_not_configure_a_park_threshold_gets_the_default_and_wakes_every_kind()
    {
        var options = ParkOptions(configured: null);

        options.DurableSleep.ParkWhenAtLeast.Should().Be(TimeSpan.FromSeconds(30));
        options.Waker.Enabled.Should().BeTrue(
            "the shipped threshold must be wired together with its waker");
        options.Waker.Kinds.Should().BeEquivalentTo(
            KindsThisHostParks,
            "a park threshold decides what parks, never what is woken, and every kind this host parks is "
            + "this waker's since the host's own resumption service went");
    }

    [Fact]
    public void An_empty_park_threshold_disables_parking_but_still_wakes_every_kind()
    {
        var options = ParkOptions(configured: "");

        options.DurableSleep.ParkWhenAtLeast.Should().BeNull();
        options.Waker.Enabled.Should().BeTrue(
            "a sleep parked before parking was disabled still needs to wake");
        options.Waker.Kinds.Should().BeEquivalentTo(
            KindsThisHostParks);
    }

    [Fact]
    public void A_deployment_that_set_a_park_threshold_parks_at_it_and_still_wakes_every_kind()
    {
        var options = ParkOptions(configured: "300");

        options.DurableSleep.ParkWhenAtLeast.Should().Be(TimeSpan.FromMinutes(5));
        options.Waker.Enabled.Should().BeTrue("nothing else would ever re-enter a parked sleep");
        options.Waker.Kinds.Should().BeEquivalentTo(
            KindsThisHostParks,
            "setting the threshold adds a kind of row, and takes no kind away from this waker");
    }

    [Fact]
    public void A_deployment_that_set_a_stop_window_gives_its_hosted_services_that_long()
    {
        ShutdownTimeout(configured: "45").Should().Be(TimeSpan.FromSeconds(45),
            "the durable-sleep waker saves the walks it resumed inside this, and is killed mid-save past it");
    }

    [Theory]
    [InlineData("4")]
    [InlineData("601")]
    public void A_stop_window_outside_its_range_stops_startup_with_a_message_that_names_the_key(string configured)
    {
        var act = () => ShutdownTimeout(configured);

        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain("Hosting:ShutdownTimeoutSeconds");
    }

    [Fact]
    public void A_deployment_that_set_no_start_window_still_bounds_the_start()
    {
        var window = StartupTimeout(configured: null);

        window.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThan(TimeSpan.FromHours(1),
            "a first load that never finishes holds the process up and silent, where only an exit lets a restart policy act");
    }

    [Fact]
    public void A_deployment_that_set_a_start_window_gives_the_start_that_long()
    {
        StartupTimeout(configured: "900").Should().Be(TimeSpan.FromSeconds(900),
            "an operator whose upgrade loads slowly has to be able to raise the bound the process exits at");
    }

    [Theory]
    [InlineData("29")]
    [InlineData("3601")]
    public void A_start_window_outside_its_range_stops_startup_with_a_message_that_names_the_key(string configured)
    {
        var act = () => StartupTimeout(configured);

        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain("Hosting:StartupTimeoutSeconds");
    }

    [Fact]
    public async Task The_cap_the_engine_parks_against_is_the_size_the_store_starts_refusing_at()
    {
        var cap = Instance<ReeveWorkflow.EntityFrameworkCore.WorkflowSuspensionOptions>(
            Registered("Coordination:Clustered", "false")).MaxStatePayloadBytes;
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns<IServiceScope>(_ => throw new PastTheCapException());
        var store = new Reeve.Infrastructure.Automations.WorkflowSuspensionService(
            scopeFactory, TestDomainMetrics.Create(),
            new Microsoft.Extensions.Logging.Abstractions.NullLogger<
                Reeve.Infrastructure.Automations.WorkflowSuspensionService>());

        var overTheCap = async () => await store.SuspendAsync(APayloadOf(cap + 1));
        var atTheCap = async () => await store.SuspendAsync(APayloadOf(cap));

        await overTheCap.Should().ThrowAsync<ReeveWorkflow.Core.Execution.SuspendPayloadTooLargeException>();
        await atTheCap.Should().ThrowAsync<PastTheCapException>(
            "a payload the engine would park is one this store writes rather than refuses");
    }

    private static ReeveWorkflow.Core.Execution.SuspendRequest APayloadOf(int bytes) => new()
    {
        ExecutionLogId = Guid.NewGuid(),
        WorkflowId = Guid.NewGuid(),
        BlockId = "sleeper",
        Kind = ReeveWorkflow.Core.Model.WorkflowSuspensionKind.Sleep,
        ConfigJson = "{}",
        StatePayloadJson = new string('x', bytes),
        SuspendedAtUtc = DateTimeOffset.UtcNow,
        TimeoutAtUtc = DateTimeOffset.UtcNow.AddMinutes(10)
    };

    private sealed class PastTheCapException : Exception;

    private static ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions ParkOptions(string? configured) =>
        EngineOptions("Workflow:Engine:DurableSleepParkWhenAtLeastSeconds", configured);

    private static TimeSpan DedupWindow(string? configured) =>
        EngineOptions("Workflow:Engine:FireDedupWindowSeconds", configured).FireDedupWindow;

    private static int? Ceiling(string? configured) =>
        EngineOptions("Workflow:Engine:ContainerTimeoutSeconds", configured).DefaultContainerTimeoutSeconds;

    private static bool AuditTransitions(string? configured)
    {
        var services = Registered("Workflow:Engine:AuditTransitions", configured);

        var defaults = Instance<ReeveWorkflow.EntityFrameworkCore.WorkflowHostDefaultsOptions>(services);
        return defaults.AuditTransitions;
    }

    private static ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions EngineOptions(
        string key, string? configured) =>
        Instance<ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions>(Registered(key, configured));

    private static TimeSpan ShutdownTimeout(string? configured)
    {
        var services = Registered("Hosting:ShutdownTimeoutSeconds", configured);
        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
    }

    private static TimeSpan StartupTimeout(string? configured)
    {
        var services = Registered("Hosting:StartupTimeoutSeconds", configured);
        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<HostOptions>>().Value.StartupTimeout;
    }

    private static T Instance<T>(IServiceCollection services) where T : class
    {
        var registered = services.LastOrDefault(d => d.ServiceType == typeof(T))?.ImplementationInstance as T;

        registered.Should().NotBeNull($"{typeof(T).Name} is registered as the instance it was configured with");
        return registered!;
    }

    private static IServiceCollection Registered(string key, string? configured)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["Workflow:Engine:ReplicaId"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
        };

        if (configured is not null)
        {
            settings[key] = configured;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostApplicationLifetime>(new StubLifetime());
        services.AddSingleton<Reeve.Application.Bootstrap.ISafeModeState>(
            new Reeve.Application.Bootstrap.SafeModeState(false, null));
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddClusterCapture(configuration);
        services.AddClusterLibraryStandIns();
        return services;
    }

    private sealed class StubNotifier : Reeve.Application.Automations.IWorkflowExecutionNotifier
    {
        public Task NotifyNodeStartedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task NotifyNodeCompletedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, IReadOnlyDictionary<string, object?> outputs,
            long durationMs, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task NotifyNodeFailedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, string error, long durationMs,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
    }
}
