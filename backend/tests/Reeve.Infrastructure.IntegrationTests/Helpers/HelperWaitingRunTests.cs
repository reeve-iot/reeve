using System.Collections.Concurrent;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins;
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

    private readonly Guid user = Guid.NewGuid();
    private readonly Guid first = Guid.NewGuid();
    private readonly Guid second = Guid.NewGuid();
    private readonly ConcurrentQueue<(Guid Helper, Guid Execution)> detached = new();
    private readonly DerivedValue derived = new();

    private WorkflowRunWorld world = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (world is not null)
        {
            await world.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_helper_change_wakes_a_parked_run_while_the_clock_stands_still()
    {
        await StartAsync([first], OneHelper);
        var id = await ParkAsync();

        await SetAsync(0, first, Met);

        await CompletesAsync(id);
    }

    [Fact]
    public async Task A_device_report_that_moves_an_expression_helper_wakes_the_run()
    {
        await StartAsync([first], OneHelper, expression: true);
        var id = await ParkAsync();

        derived.Value = "1000";
        await Helper(0, first).InputsChangedAsync(Sensor);

        await CompletesAsync(id);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    public async Task Changes_that_leave_the_condition_false_commit_nothing(int changes)
    {
        await StartAsync([first], OneHelper);
        var quiet = await ParkAsync();
        var quietPark = (await world.RowAsync(quiet)).Revision;
        await SetAsync(0, first, Met);
        await CompletesAsync(quiet);
        var commitsToFinish = (await world.RowAsync(quiet)).Revision - quietPark;
        await SetAsync(0, first, 0);
        var id = await ParkAsync();
        var park = (await world.RowAsync(id)).Revision;
        var delivered = world.Trace.DeliveriesOf(id);

        for (var value = 1; value <= changes; value++)
        {
            await SetAsync(0, first, value);
        }

        await DeliveriesReachAsync(id, delivered + changes);
        (await world.RowAsync(id)).Revision.Should().Be(park);

        await SetAsync(0, first, Met);
        await CompletesAsync(id);
        ((await world.RowAsync(id)).Revision - park).Should().Be(commitsToFinish);
    }

    [Fact]
    public async Task A_change_between_the_evaluation_and_the_attachment_is_not_lost()
    {
        await StartAsync([first], OneHelper, beforeParking: () => SetAsync(0, first, Met));

        var id = await AdmitAndRunAsync();

        await CompletesAsync(id);
    }

    [Fact]
    public async Task A_run_waiting_on_several_helpers_goes_on_when_all_of_them_meet_the_condition()
    {
        await StartAsync([first, second], BothHelpers);
        var id = await ParkAsync();
        var park = (await world.RowAsync(id)).Revision;
        var delivered = world.Trace.DeliveriesOf(id);

        await SetAsync(0, first, Met);
        await DeliveriesReachAsync(id, delivered + 1);
        (await world.RowAsync(id)).Revision.Should().Be(park);
        await SetAsync(0, second, Met);

        await CompletesAsync(id);
    }

    [Fact]
    public async Task A_change_after_the_helper_grain_and_the_run_grain_were_restarted_wakes_the_run()
    {
        await StartAsync([first], OneHelper);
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

    [Fact]
    public async Task A_helper_grain_moved_to_another_replica_still_wakes_a_run_opened_again()
    {
        await StartAsync([first], OneHelper);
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
            () => Task.FromResult(detached.Contains((first, id)) && detached.Contains((second, id))),
            WorkflowRunWorld.Generous);
    }

    private async Task StartAsync(
        IReadOnlyList<Guid> helpers, string predicate, bool expression = false, Func<Task>? beforeParking = null)
    {
        world = await WorkflowRunWorld.StartAsync(0, [("w", HelperWaitBlock.TypeId)], new WorkflowRunWorldSettings
        {
            ExtraBlocks = [new HelperWaitBlock(helpers, beforeParking ?? (() => Task.CompletedTask))],
            CompileHelpers = new AnyIntHelpers(),
            HelperPredicate = predicate,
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
            : new RecordingDetaches(ActivatorUtilities.CreateInstance<GrainHelperValues>(provider), detached));
        services.AddSingleton<HelperResolver>();
        services.AddSingleton<IHelperResolver>(provider => provider.GetRequiredService<HelperResolver>());
    }

    private async Task<Guid> AdmitAndRunAsync()
    {
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        return id;
    }

    private async Task<Guid> ParkAsync()
    {
        var id = await AdmitAndRunAsync();
        await world.ParkedAsync(id);
        await DeliveriesReachAsync(id, 0);
        return id;
    }

    private async Task CompletesAsync(Guid id) =>
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);

    private Task DeliveriesReachAsync(Guid id, int count) => Spin.UntilAsync(
        () => Task.FromResult(world.Trace.DeliveriesOf(id) >= count), WorkflowRunWorld.Generous,
        $"the run was not delivered to {count} times");

    private IHelperGrain Helper(int silo, Guid helperId) => world.Cluster.Silos[silo].Grains.GetGrain<IHelperGrain>(helperId);

    private async Task SetAsync(int silo, Guid helperId, int value) =>
        (await Helper(silo, helperId).SetAsync($"{value}")).Should().BeOfType<HelperAnswer.Held>();

    private async Task<SiloAddress[]> HostsOfHelperAsync(Guid helperId)
    {
        var grain = Helper(0, helperId).GetGrainId();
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
        private volatile string value = "0";

        public string Value
        {
            set => this.value = value;
        }

        public Task<HelperEvaluation> EvaluateAsync(HelperDefinition helper, CancellationToken cancellationToken) =>
            Task.FromResult(new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.Ok, null, value));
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

    private sealed class RecordingDetaches(ILiveHelperValues inner, ConcurrentQueue<(Guid, Guid)> detached) : ILiveHelperValues
    {
        public Task<IReadOnlyDictionary<Guid, HelperReading>> ReadAsync(
            IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken) =>
            inner.ReadAsync(helperIds, cancellationToken);

        public Task<IReadOnlyDictionary<Guid, HelperReading>> ReadAnsweringAsync(
            IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken) =>
            inner.ReadAnsweringAsync(helperIds, cancellationToken);

        public Task<HelperAnswer> SetAsync(Guid helperId, string valueJson, CancellationToken cancellationToken) =>
            inner.SetAsync(helperId, valueJson, cancellationToken);

        public Task<HelperAnswer> IncrementAsync(Guid helperId, long delta, CancellationToken cancellationToken) =>
            inner.IncrementAsync(helperId, delta, cancellationToken);

        public Task ResetAsync(IReadOnlyCollection<Guid> helperIds) => inner.ResetAsync(helperIds);

        public Task AttachAsync(Guid helperId, Guid executionId, long waitSequence) =>
            inner.AttachAsync(helperId, executionId, waitSequence);

        public async Task DetachAsync(Guid helperId, Guid executionId, long waitSequence)
        {
            await inner.DetachAsync(helperId, executionId, waitSequence);
            detached.Enqueue((helperId, executionId));
        }
    }
}
