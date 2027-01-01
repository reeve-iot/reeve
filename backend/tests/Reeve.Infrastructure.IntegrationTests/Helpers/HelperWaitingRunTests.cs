using System.Collections.Concurrent;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Clock;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperWaitingRunTests : IAsyncLifetime
{
    private const int Met = 1000;
    private const string OneHelper = "expr:${helper.first} > 500";
    private const string BothHelpers = "expr:${helper.first} > 500 && ${helper.second} > 500";

    private static readonly Guid Sensor = Guid.NewGuid();

    private enum HelperCall
    {
        Read,
        Attached,
        Detached,
    }

    private readonly Guid user = Guid.NewGuid();
    private readonly Guid first = Guid.NewGuid();
    private readonly Guid second = Guid.NewGuid();
    private readonly ConcurrentQueue<(HelperCall Kind, Guid Helper, Guid Execution)> calls = new();
    private readonly DerivedValue derived = new();

    private WorkflowRunWorld world = null!;
    private IReadOnlyList<Guid> waited = [];
    private bool withClock;
    private bool failReads;
    private Func<Task> afterResolving = () => Task.CompletedTask;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (world is not null)
        {
            await world.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_helper_change_wakes_a_parked_run_while_the_clock_stands_still(bool template)
    {
        await StartAsync([first], OneHelper, template: template);
        var id = await ParkAsync();

        await SetAsync(0, first, Met);

        await CompletesAsync(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_device_report_that_moves_an_expression_helper_wakes_the_run(bool template)
    {
        await StartAsync([first], OneHelper, expression: true, template: template);
        var id = await ParkAsync();

        derived.Value = "1000";
        await Helper(0, first).InputsChangedAsync(Sensor);

        await CompletesAsync(id);
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(100, false)]
    [InlineData(10, true)]
    [InlineData(100, true)]
    public async Task Changes_that_leave_the_condition_false_commit_nothing(int changes, bool template)
    {
        await StartAsync([first], OneHelper, template: template);
        var quiet = await ParkAsync();
        var quietPark = (await world.RowAsync(quiet)).Revision;
        await SetAsync(0, first, Met);
        await CompletesAsync(quiet);
        var commitsToFinish = (await world.RowAsync(quiet)).Revision - quietPark;
        await SetAsync(0, first, 0);
        var id = await ParkAsync();
        var park = (await world.RowAsync(id)).Revision;
        var delivered = world.Trace.DeliveriesOf(id);
        await world.WatchRunWritesAsync();

        for (var value = 1; value <= changes; value++)
        {
            await SetAsync(0, first, value);
        }

        await DeliveriesReachAsync(id, delivered + changes);
        (await world.RowAsync(id)).Revision.Should().Be(park);
        (await world.RunWritesAsync(id)).Should().Be(0);

        await SetAsync(0, first, Met);
        await CompletesAsync(id);
        ((await world.RowAsync(id)).Revision - park).Should().Be(commitsToFinish);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_between_the_evaluation_and_the_attachment_is_not_lost(bool template)
    {
        await StartAsync([first], OneHelper, template: template, beforeParking: () => SetAsync(0, first, Met));

        var id = await AdmitAndRunAsync();

        await CompletesAsync(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_waiting_on_several_helpers_goes_on_when_all_of_them_meet_the_condition(bool template)
    {
        await StartAsync([first, second], BothHelpers, template: template);
        var id = await ParkAsync();
        var park = (await world.RowAsync(id)).Revision;
        var delivered = world.Trace.DeliveriesOf(id);

        await SetAsync(0, first, Met);
        await DeliveriesReachAsync(id, delivered + 1);
        (await world.RowAsync(id)).Revision.Should().Be(park);
        await SetAsync(0, second, Met);

        await CompletesAsync(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_after_the_helper_grain_and_the_run_grain_were_restarted_wakes_the_run(bool template)
    {
        await StartAsync([first], OneHelper, template: template);
        var id = await ParkAsync();
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        await EndHelperGrainAsync(first);

        await SetAsync(1, first, Met);

        await CompletesAsync(id);
    }

    [Fact]
    public async Task A_helper_grain_that_starts_again_asks_the_waiting_run_about_a_change_nobody_announced()
    {
        await StartAsync([first], OneHelper);
        var id = await ParkAsync();
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        await EndHelperGrainAsync(first);
        await using (var database = Open())
        {
            await database.Helpers.Where(row => row.Id == first)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ValueJson, "1000"));
        }

        await Helper(1, first).ReadAsync();

        await CompletesAsync(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_helper_grain_moved_to_another_replica_still_wakes_a_run_opened_again(bool template)
    {
        await StartAsync([first], OneHelper, template: template);
        var id = await ParkAsync();
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        var target = world.Cluster.Silos[1];

        await MoveHelperAsync(first, target);
        await SetAsync(0, first, Met);

        await CompletesAsync(id);
    }

    [Fact]
    public async Task A_change_taken_on_a_stopping_replica_wakes_the_run()
    {
        await StartAsync([first], OneHelper);
        var id = await ParkAsync();
        world.Cluster.Silos[0].Main.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        await SetAsync(1, first, Met);

        await CompletesAsync(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_helper_asks_the_waiting_run_to_check_again(bool helperGrainEnded)
    {
        await StartAsync([first], OneHelper);
        var id = await ParkAsync();
        if (helperGrainEnded)
        {
            await EndHelperGrainAsync(first);
        }

        var delivered = world.Trace.DeliveriesOf(id);
        await using (var database = Open())
        {
            await database.Helpers.Where(row => row.Id == first).ExecuteDeleteAsync();
        }

        await Helper(0, first).ResetAsync();

        await DeliveriesReachAsync(id, delivered + 1);
    }

    [Fact]
    public async Task A_run_that_left_the_wait_is_detached_from_every_helper()
    {
        await StartAsync([first, second], BothHelpers);
        var id = await ParkAsync();

        await SetAsync(0, first, Met);
        await SetAsync(0, second, Met);
        await CompletesAsync(id);

        await Spin.UntilAsync(
            () => Task.FromResult(HasDetached(first, id) && HasDetached(second, id)),
            WorkflowRunWorld.Generous);
    }

    [Fact]
    public async Task An_older_wait_neither_replaces_nor_detaches_the_held_one()
    {
        await StartAsync([first, second], BothHelpers);
        var id = await ParkAsync();
        var sequence = (await world.RowAsync(id)).WaitSequence;
        var delivered = world.Trace.DeliveriesOf(id);

        await Helper(0, first).AttachAsync(id, sequence - 1);
        await Helper(0, first).DetachAsync(id, sequence - 1);
        await SetAsync(0, first, 1);

        await DeliveriesReachAsync(id, delivered + 1);
        await Helper(0, first).DetachAsync(id, sequence);
        await SetAsync(0, first, Met);
        await SetAsync(0, second, Met);
        await CompletesAsync(id);
        world.Trace.DeliveriesOf(id).Should().Be(delivered + 2);
    }

    [Fact]
    public async Task A_change_of_the_status_alone_asks_nobody()
    {
        await StartAsync([first], OneHelper, expression: true);
        var id = await ParkAsync();
        var delivered = world.Trace.DeliveriesOf(id);

        derived.Status = HelperEvaluationStatus.EvaluationError;
        derived.Value = null;
        await Helper(0, first).InputsChangedAsync(Sensor);
        await Spin.UntilAsync(
            async () => await Helper(0, first).ReadAsync() is HelperAnswer.Held held
                && held.Reading.Status == HelperEvaluationStatus.EvaluationError,
            WorkflowRunWorld.Generous);
        derived.Status = HelperEvaluationStatus.Ok;
        derived.Value = "1000";
        await Helper(0, first).InputsChangedAsync(Sensor);

        await CompletesAsync(id);
        world.Trace.DeliveriesOf(id).Should().Be(delivered + 1);
    }

    [Fact]
    public async Task A_delivery_to_a_finished_run_detaches_it_from_the_helper()
    {
        await StartAsync([first], OneHelper);
        var id = await ParkAsync();
        var sequence = (await world.RowAsync(id)).WaitSequence;
        await SetAsync(0, first, Met);
        await CompletesAsync(id);
        await Spin.UntilAsync(() => Task.FromResult(HasDetached(first, id)), WorkflowRunWorld.Generous);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        var finished = (await world.RowAsync(id)).Revision;
        calls.Clear();
        await Helper(0, first).AttachAsync(id, sequence);

        await SetAsync(0, first, 0);

        await Spin.UntilAsync(() => Task.FromResult(HasDetached(first, id)), WorkflowRunWorld.Generous);
        (await world.RowAsync(id)).Revision.Should().Be(finished);
    }

    [Fact]
    public async Task A_change_nobody_delivered_is_checked_when_the_cluster_starts_again()
    {
        withClock = true;
        await StartAsync([first], OneHelper);
        var id = await ParkAsync();
        foreach (var silo in world.Cluster.Silos)
        {
            await world.Cluster.StopAsync(silo);
        }

        await StoreAsync(first, "1000");
        await world.Cluster.AddSiloAsync();
        await EnsureClockAsync();

        await CompletesAsync(id);
    }

    [Fact]
    public async Task A_replica_that_leaves_makes_the_clock_ask_the_runs_waiting_on_helpers()
    {
        withClock = true;
        await StartAsync([first], OneHelper);
        await world.Cluster.AddSiloAsync();
        var done = await ParkAsync();
        await SetAsync(0, first, Met);
        await CompletesAsync(done);
        var finished = (await world.RowAsync(done)).Revision;
        await SetAsync(0, first, 0);
        var waiting = await ParkAsync();
        var park = (await world.RowAsync(waiting)).Revision;
        await EndHelperGrainAsync(first);
        var seen = calls.Count;

        await world.Cluster.StopAsync(world.Cluster.Silos[1]);
        await EnsureClockAsync();
        await Spin.UntilAsync(
            () => Task.FromResult(calls.Skip(seen).Any(call => call.Kind == HelperCall.Read)), WorkflowRunWorld.Generous,
            "the run that still waits was not asked to check");

        (await world.RowAsync(waiting)).Revision.Should().Be(park);
        (await world.RowAsync(done)).Revision.Should().Be(finished);
        await StoreAsync(first, "1000");
        await EndHelperGrainAsync(first);
        await world.Cluster.StopAsync(world.Cluster.Silos[1]);
        await EnsureClockAsync();
        await CompletesAsync(waiting);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    public async Task A_template_that_reads_the_time_is_checked_again_and_commits_nothing_until_it_holds(int checks)
    {
        var reached = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 500_000;
        var timers = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await StartAsync([], $"expr:${{now.epoch}} >= {reached}", template: true, grainClock: timers, timeoutSeconds: 864_000);
        var id = await AdmitAndRunAsync();
        (await world.ParkedAsync(id)).ParkedKind.Should().Be(MachineRunParkedKind.Recheck);
        await CheckedAsync(timers, id, world.Trace.StepsOf(id));
        await world.WatchRunWritesAsync();

        for (var check = 0; check < checks; check++)
        {
            await CheckedAsync(timers, id, world.Trace.StepsOf(id));
        }

        (await world.RunWritesAsync(id)).Should().Be(0);
        world.Clock.Advance(TimeSpan.FromSeconds(500_000));
        await Spin.UntilAsync(
            async () =>
            {
                timers.Advance(WaitTemplateBlock.ClockRecheckInterval);
                return (await world.RowAsync(id)).State == MachineRunState.Finished;
            },
            WorkflowRunWorld.Generous);
        (await world.RowAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepOutputsAsync(id, "w")).Should().Contain("satisfied");
    }

    [Fact]
    public async Task A_template_waiting_on_a_helper_times_out()
    {
        var timers = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await StartAsync([first], OneHelper, template: true, grainClock: timers);
        var id = await ParkAsync();

        world.Clock.Advance(TimeSpan.FromHours(2));
        await Spin.UntilAsync(
            async () =>
            {
                timers.Advance(TimeSpan.FromMinutes(1));
                return (await world.RowAsync(id)).State == MachineRunState.Finished;
            },
            WorkflowRunWorld.Generous);

        (await world.StepOutputsAsync(id, "w")).Should().Contain("timed_out");
    }

    [Fact]
    public async Task A_parked_template_run_moved_to_another_replica_still_wakes()
    {
        await StartAsync([first], OneHelper, template: true);
        var id = await ParkAsync();
        var target = world.Cluster.Silos[1];

        RequestContext.Set(IPlacementDirector.PlacementHintKey, target.Address);
        try
        {
            await world.Grain(world.Cluster.Silos[0], id).AsReference<IGrainManagementExtension>().MigrateOnIdle();
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }

        var run = world.Grain(world.Cluster.Silos[0], id).GetGrainId();
        await Spin.UntilAsync(
            async () => await HostsOfAsync(run) is [var host] && host.Equals(target.Address), WorkflowRunWorld.Generous);
        await SetAsync(0, first, Met);

        await CompletesAsync(id);
    }

    [Fact]
    public async Task A_helper_deleted_while_a_template_waits_on_it_fails_the_run()
    {
        await StartAsync([first], OneHelper, template: true);
        var id = await ParkAsync();
        await using (var database = Open())
        {
            await database.Helpers.Where(row => row.Id == first).ExecuteDeleteAsync();
        }

        await Helper(0, first).ResetAsync();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Failed);
        (await world.FailureCodeAsync(id)).Should().Be("expression-runtime-error");
    }

    [Fact]
    public async Task A_helper_that_cannot_be_read_during_a_check_fails_the_run()
    {
        await StartAsync([first], OneHelper, template: true);
        var id = await ParkAsync();
        failReads = true;

        await SetAsync(0, first, 1);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Failed);
        (await world.FailureCodeAsync(id)).Should().Be("expression-runtime-error");
    }

    [Fact]
    public async Task A_template_naming_a_helper_that_does_not_exist_is_rechecked_and_fails_once_it_needs_the_value()
    {
        await StartAsync([first], "expr:${helper.first} > 500 && ${helper.missing} > 1", template: true);
        var id = await ParkAsync();
        (await world.RowAsync(id)).ParkedKind.Should().Be(MachineRunParkedKind.Recheck);

        await SetAsync(0, first, Met);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Failed);
        (await world.FailureCodeAsync(id)).Should().Be("expression-runtime-error");
    }

    private Task CheckedAsync(FakeTimeProvider timers, Guid id, int steps) => Spin.UntilAsync(
        () =>
        {
            world.Clock.Advance(WaitTemplateBlock.ClockRecheckInterval);
            timers.Advance(WaitTemplateBlock.ClockRecheckInterval);
            return Task.FromResult(world.Trace.StepsOf(id) > steps);
        },
        WorkflowRunWorld.Generous,
        "the run was not checked again");

    [Fact]
    public async Task A_detach_on_a_helper_without_a_row_leaves_no_activation()
    {
        await StartAsync([first], OneHelper);
        var unknown = Guid.NewGuid();

        await Helper(0, unknown).DetachAsync(Guid.NewGuid(), 1);

        await Spin.UntilAsync(async () => (await HostsOfHelperAsync(unknown)).Length == 0, WorkflowRunWorld.Generous);
    }

    private async Task EnsureClockAsync()
    {
        if (withClock)
        {
            await world.Cluster.EnsureRunningAsync<IAutomationClock>();
        }
    }

    private async Task StoreAsync(Guid helperId, string valueJson)
    {
        await using var database = Open();
        await database.Helpers.Where(row => row.Id == helperId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ValueJson, valueJson));
    }

    private void HostClock(IServiceCollection services)
    {
        var view = new FakeConfigView<HelperState>();
        view.Publish(HelperState.Load([new HelperRow(first, "first", null, Type: HelperType.Counter)], []));
        var devices = new FakeConfigView<DeviceState>();
        devices.Publish(DeviceState.Load([]));
        var requests = Substitute.For<IHelperEvaluationRequests>();
        requests.RequestAsync(Arg.Any<Guid>()).Returns(true);
        var openAlerts = Substitute.For<IOpenAlertReader>();
        openAlerts.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);
        var plugins = Substitute.For<IEnabledPlugins>();
        plugins.AreReadyAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(true);

        services.AddSingleton<IConfigView<HelperState>>(view);
        services.AddSingleton<IConfigView<DeviceState>>(devices);
        services.AddTriggerMarks();
        services.AddSingleton(Substitute.For<IAutomationFires>());
        services.AddSingleton(HomeConfigs.Provider(new HomeConfig("Home", 52.23, 21.01, 100, "UTC", null, null)));
        services.AddSingleton(Substitute.For<IConfigView<AutomationState>>());
        services.AddSingleton(requests);
        services.AddSingleton(new HelperGraphs(view, devices, requests, NullLogger<HelperGraphs>.Instance));
        services.AddSingleton(Options.Create(new HelpersOptions { TimeTickIntervalSeconds = 0 }));
        services.AddSingleton(new TriggerArmAlerts(
            Substitute.For<ITriggerArmAlertFacts>(), Substitute.For<IAlertRegistry>(), openAlerts, Substitute.For<ISystemClock>(),
            NullLogger<TriggerArmAlerts>.Instance));
        services.TryAddSingleton(Substitute.For<IAlertRegistry>());
        services.AddSingleton(plugins);
        services.AddSingleton<IHelperWaitingRuns, HelperWaitingRuns>();
        services.AddAutomationClock();
    }

    private async Task StartAsync(
        IReadOnlyList<Guid> helpers, string predicate, bool expression = false, Func<Task>? beforeParking = null,
        bool template = false, FakeTimeProvider? grainClock = null, int timeoutSeconds = 3600)
    {
        afterResolving = template ? beforeParking ?? (() => Task.CompletedTask) : () => Task.CompletedTask;
        world = await WorkflowRunWorld.StartAsync(0, [("w", template ? "WaitTemplate" : HelperWaitBlock.TypeId)], new WorkflowRunWorldSettings
        {
            ExtraBlocks = template ? [] : [new HelperWaitBlock(helpers, beforeParking ?? (() => Task.CompletedTask))],
            CompileHelpers = new AnyIntHelpers(),
            HelperPredicate = predicate,
            TemplateExpression = predicate,
            TemplateTimeoutSeconds = timeoutSeconds,
            GrainClock = grainClock,
            HelperHosting = Host,
            Traced = true,
        });
        await using (var database = Open())
        {
            await database.SeedUserAsync(user);
            foreach (var (helperId, name) in new[] { (first, "first"), (second, "second") })
            {
                var helper = expression
                    ? new Helper(helperId, HelperType.ExpressionDerived, name, name, "0", "{}", null, user, world.Clock.GetUtcNow(),
                        resultType: "Int")
                    : new Helper(helperId, HelperType.Counter, name, name, "0", "{}", null, user, world.Clock.GetUtcNow());
                if (expression)
                {
                    helper.SetExpression("1 + 2", 0, world.Clock.GetUtcNow());
                }

                database.Helpers.Add(helper);
            }

            await database.SaveChangesAsync();
        }

        await world.Cluster.AddSiloAsync();
        await world.Cluster.AddSiloAsync();
        await EnsureClockAsync();
        waited = helpers;
        foreach (var helperId in helpers)
        {
            await Helper(0, helperId).ReadAsync();
        }
    }

    private void Host(IServiceCollection services, string connectionString)
    {
        DeviceRows.AddDatabase(services, DeviceRows.Pooled(connectionString));
        services.AddHelperValueWriter();
        services.AddSingleton<IConfigView<HelperState>>(new FakeConfigView<HelperState>());
        services.AddSingleton<IConfigView<DeviceState>>(new FakeConfigView<DeviceState>());
        services.AddSingleton<ISystemClock>(new TestClock(DateTimeOffset.UtcNow));
        services.AddSingleton<IHelperRealtimeNotifier>(new NoHelperRealtimeNotifier());
        services.AddSingleton<IHelperEvaluator>(derived);
        services.AddBackendSiloService<IHelperEvaluator>();
        services.AddSingleton(new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance));
        services.AddSingleton<ILiveHelperValues>(provider => provider.GetService<IBackendCluster>() is null
            ? Substitute.For<ILiveHelperValues>()
            : new RecordingCalls(ActivatorUtilities.CreateInstance<GrainHelperValues>(provider), calls, () => failReads));
        services.AddSingleton<HelperResolver>();
        services.AddSingleton<IHelperResolver>(provider => provider.GetRequiredService<HelperResolver>());
        services.AddSingleton<IHelperIds>(provider =>
            new HookedIds(provider.GetRequiredService<HelperResolver>(), () => afterResolving()));
        if (withClock)
        {
            HostClock(services);
        }
    }

    private async Task<Guid> AdmitAndRunAsync()
    {
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        return id;
    }

    private async Task<Guid> ParkAsync()
    {
        var seen = calls.Count;
        var id = await AdmitAndRunAsync();
        await world.ParkedAsync(id);
        await Spin.UntilAsync(
            () => Task.FromResult(CheckedAfterAttaching([.. calls.Skip(seen)], id)), WorkflowRunWorld.Generous,
            "the parked run did not check again after it attached");
        return id;
    }

    private bool CheckedAfterAttaching((HelperCall Kind, Guid Helper, Guid Execution)[] seen, Guid id)
    {
        var attached = Array.FindLastIndex(seen, call => call.Kind == HelperCall.Attached && call.Execution == id);
        return waited.All(helper => seen.Contains((HelperCall.Attached, helper, id)))
            && Array.FindLastIndex(seen, call => call.Kind == HelperCall.Read) > attached;
    }

    private bool HasDetached(Guid helperId, Guid id) => calls.Contains((HelperCall.Detached, helperId, id));

    private async Task CompletesAsync(Guid id) =>
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);

    private Task DeliveriesReachAsync(Guid id, int count) => Spin.UntilAsync(
        () => Task.FromResult(world.Trace.DeliveriesOf(id) >= count), WorkflowRunWorld.Generous,
        $"the run was not delivered to {count} times");

    private IHelperGrain Helper(int silo, Guid helperId) => world.Cluster.Silos[silo].Grains.GetGrain<IHelperGrain>(helperId);

    private async Task SetAsync(int silo, Guid helperId, int value) =>
        (await Helper(silo, helperId).SetAsync($"{value}")).Should().BeOfType<HelperAnswer.Held>();

    private Task<SiloAddress[]> HostsOfHelperAsync(Guid helperId) => HostsOfAsync(Helper(0, helperId).GetGrainId());

    private async Task<SiloAddress[]> HostsOfAsync(GrainId grain)
    {
        var statistics = await world.Cluster.Silos[0].Grains.GetGrain<IManagementGrain>(0).GetDetailedGrainStatistics();
        return [.. statistics.Where(active => active.GrainId == grain).Select(active => active.SiloAddress)];
    }

    private async Task EndHelperGrainAsync(Guid helperId)
    {
        await Helper(0, helperId).AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        await Spin.UntilAsync(async () => (await HostsOfHelperAsync(helperId)).Length == 0, WorkflowRunWorld.Generous);
    }

    private async Task MoveHelperAsync(Guid helperId, ClusterSilo target)
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, target.Address);
        try
        {
            await Helper(0, helperId).AsReference<IGrainManagementExtension>().MigrateOnIdle();
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }

        await Spin.UntilAsync(
            async () => await HostsOfHelperAsync(helperId) is [var host] && host.Equals(target.Address), WorkflowRunWorld.Generous);
    }

    private ReeveDbContext Open() => new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(world.Cluster.ConnectionString).UseTimescaleDb().Options);

    private sealed class DerivedValue : IHelperEvaluator
    {
        private volatile string? value = "0";
        private volatile HelperEvaluationStatus status = HelperEvaluationStatus.Ok;

        public string? Value
        {
            set => this.value = value;
        }

        public HelperEvaluationStatus Status
        {
            set => status = value;
        }

        public Task<HelperEvaluation> EvaluateAsync(HelperDefinition helper, CancellationToken cancellationToken) =>
            Task.FromResult(new HelperEvaluation(TimeSpan.Zero, status, null, value));
    }

    private sealed class AnyIntHelpers : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Int")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(new Dictionary<HelperPath, object?>());
    }

    private sealed class HookedIds(IHelperIds inner, Func<Task> resolved) : IHelperIds
    {
        public async Task<IReadOnlyDictionary<HelperPath, Guid>> ResolveIdsAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
        {
            var ids = await inner.ResolveIdsAsync(paths, cancellationToken);
            await resolved();
            return ids;
        }
    }

    private sealed class RecordingCalls(
        ILiveHelperValues inner, ConcurrentQueue<(HelperCall, Guid, Guid)> calls, Func<bool> failReads) : ILiveHelperValues
    {
        public async Task<IReadOnlyDictionary<Guid, HelperReading>> ReadAsync(
            IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken)
        {
            if (failReads())
            {
                throw new TimeoutException("The helper did not answer.");
            }

            var read = await inner.ReadAsync(helperIds, cancellationToken);
            Read(helperIds);
            return read;
        }

        public async Task<IReadOnlyDictionary<Guid, HelperReading>> ReadAnsweringAsync(
            IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken)
        {
            var read = await inner.ReadAnsweringAsync(helperIds, cancellationToken);
            Read(helperIds);
            return read;
        }

        public Task<HelperAnswer> SetAsync(Guid helperId, string valueJson, CancellationToken cancellationToken) =>
            inner.SetAsync(helperId, valueJson, cancellationToken);

        public Task<HelperAnswer> IncrementAsync(Guid helperId, long delta, CancellationToken cancellationToken) =>
            inner.IncrementAsync(helperId, delta, cancellationToken);

        public Task ResetAsync(IReadOnlyCollection<Guid> helperIds) => inner.ResetAsync(helperIds);

        public async Task AttachAsync(Guid helperId, Guid executionId, long waitSequence)
        {
            await inner.AttachAsync(helperId, executionId, waitSequence);
            calls.Enqueue((HelperCall.Attached, helperId, executionId));
        }

        public async Task DetachAsync(Guid helperId, Guid executionId, long waitSequence)
        {
            await inner.DetachAsync(helperId, executionId, waitSequence);
            calls.Enqueue((HelperCall.Detached, helperId, executionId));
        }

        private void Read(IReadOnlyCollection<Guid> helperIds)
        {
            foreach (var helperId in helperIds)
            {
                calls.Enqueue((HelperCall.Read, helperId, Guid.Empty));
            }
        }
    }
}
