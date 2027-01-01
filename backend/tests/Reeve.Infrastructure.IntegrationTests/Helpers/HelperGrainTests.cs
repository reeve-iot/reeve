using System.Collections.Concurrent;
using System.Data.Common;
using System.Threading.Channels;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperGrainTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(10);
    private static readonly Guid Sensor = Guid.NewGuid();
    private static readonly TimeSpan ChangeWindow = TimeSpan.FromMilliseconds(250);

    private readonly FakeTimeProvider time = new(TimeProvider.System.GetUtcNow());
    private readonly ScriptedEvaluator evaluator = new();
    private readonly CommandCounter commands = new();
    private readonly HelperWrites writes = new();
    private readonly FakeConfigView<HelperState> view = new();
    private readonly ConcurrentQueue<(string Silo, Guid Helper, string Previous, string Next)> changes = new();
    private readonly ConcurrentQueue<(string Next, DateTimeOffset? ObservedAtUtc)> times = new();
    private readonly Guid user = Guid.NewGuid();
    private readonly PushedToBrowsers pushed = new();

    private BackendTestCluster cluster = null!;
    private Guid helper;

    public async ValueTask InitializeAsync()
    {
        cluster = await BackendTestCluster.StartAsync(0, new SiloSetup
        {
            Clock = time,
            Services = Compose,
            ServicesOfSilo = ComposeSilo,
        });
        await using (var database = Open())
        {
            await database.SeedUserAsync(user);
        }

        await cluster.AddSiloAsync();
        await cluster.AddSiloAsync();
        helper = await SeedAsync(HelperType.Counter, "0");
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task Requests_of_two_replicas_during_a_pass_are_evaluated_after_it()
    {
        await RequestAsync(cluster.Silos[0], helper);
        var first = await evaluator.NextAsync();

        await RequestAsync(cluster.Silos[0], helper);
        await RequestAsync(cluster.Silos[1], helper);
        evaluator.TryNext(out _).Should().BeFalse("the helper is being evaluated");
        first.Ends(TimeSpan.Zero);

        var second = await evaluator.NextAsync();
        second.Helper.Should().Be(helper);
        second.Ends(TimeSpan.Zero);
    }

    [Fact]
    public async Task Requests_within_the_debounce_are_evaluated_at_its_end()
    {
        await RequestAsync(cluster.Silos[0], helper);
        (await evaluator.NextAsync()).Ends(Debounce);

        await RequestAsync(cluster.Silos[0], helper);
        time.Advance(Debounce - TimeSpan.FromSeconds(1));
        await RequestAsync(cluster.Silos[1], helper);
        evaluator.TryNext(out _).Should().BeFalse("the debounce has not passed");
        time.Advance(TimeSpan.FromSeconds(1));

        (await evaluator.NextAsync()).Ends(Debounce);
    }

    [Fact]
    public async Task A_failed_pass_does_not_lose_the_request_made_during_it()
    {
        await RequestAsync(cluster.Silos[0], helper);
        var failing = await evaluator.NextAsync();
        await RequestAsync(cluster.Silos[1], helper);

        failing.End.SetException(new InvalidOperationException("the database is gone"));

        (await evaluator.NextAsync()).Ends(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_helper_being_evaluated_does_not_hold_up_another()
    {
        var other = await SeedAsync(HelperType.Counter, "0");
        await RequestAsync(cluster.Silos[0], helper);
        var held = await evaluator.NextAsync();

        await RequestAsync(cluster.Silos[0], other);

        var second = await evaluator.NextAsync();
        second.Helper.Should().Be(other);
        second.Ends(TimeSpan.Zero);
        held.Ends(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_request_that_reaches_a_stopping_replica_is_evaluated_on_another()
    {
        await RequestAsync(cluster.Silos[0], helper);
        var first = await evaluator.NextAsync();
        first.Silo.Should().Be(cluster.Silos[0].Name);
        first.Ends(TimeSpan.Zero);
        cluster.Silos[0].Main.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        await RequestAsync(cluster.Silos[1], helper);

        var second = await evaluator.NextAsync();
        second.Silo.Should().Be(cluster.Silos[1].Name);
        second.Ends(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_change_from_a_late_report_carries_its_time_and_the_next_one_does_not()
    {
        var now = time.GetUtcNow();
        var late = now.AddMinutes(-5);
        await RequestAsync(cluster.Silos[0], helper);
        var fresh = await evaluator.NextAsync();
        await RequestAsync(cluster.Silos[1], helper, late);
        fresh.End.SetResult(new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.Ok, null, "1"));
        var second = await evaluator.NextAsync();
        await RequestAsync(cluster.Silos[0], helper);
        second.End.SetResult(new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.Ok, null, "2"));

        var third = await evaluator.NextAsync();
        third.End.SetResult(new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.Ok, null, "3"));

        await Spin.UntilAsync(() => Task.FromResult(times.Count == 3), Generous);
        times.Should().Equal(("1", late), ("2", late), ("3", now));
    }

    [Fact]
    public async Task A_late_report_whose_device_has_a_fresh_value_by_then_does_not_count()
    {
        var now = time.GetUtcNow();
        await RequestAsync(cluster.Silos[0], helper, now.AddMinutes(-5));
        var pass = await evaluator.NextAsync();

        pass.End.SetResult(new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.Ok, null, "1", new HashSet<Guid> { Sensor }));

        await Spin.UntilAsync(() => Task.FromResult(!times.IsEmpty), Generous);
        times.Should().Equal(("1", now));
    }

    [Fact]
    public async Task A_late_report_waiting_on_a_stopping_replica_keeps_its_time_on_the_next_one()
    {
        var late = time.GetUtcNow().AddMinutes(-5);
        await RequestAsync(cluster.Silos[0], helper);
        (await evaluator.NextAsync()).Ends(Debounce);
        await RequestAsync(cluster.Silos[0], helper, late);

        cluster.Silos[0].Main.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await RequestAsync(cluster.Silos[1], helper);
        time.Advance(Debounce);

        var moved = await evaluator.NextAsync();
        moved.Silo.Should().Be(cluster.Silos[1].Name);
        moved.End.SetResult(new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.Ok, null, "1"));
        await Spin.UntilAsync(() => Task.FromResult(!times.IsEmpty), Generous);
        times.Should().Equal(("1", late));
    }

    [Fact]
    public async Task A_replica_that_stops_cancels_its_pass_and_the_next_request_is_evaluated_on_another()
    {
        await RequestAsync(cluster.Silos[0], helper);
        var held = await evaluator.NextAsync();

        await cluster.StopAsync(cluster.Silos[0]);

        held.Cancelled.IsCancellationRequested.Should().BeTrue();
        await RequestAsync(cluster.Silos[0], helper);
        (await evaluator.NextAsync()).Ends(TimeSpan.Zero);
    }

    [Fact]
    public async Task An_evaluation_that_changes_nothing_sends_no_statement()
    {
        await EvaluateAsync(new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.Ok, ValueJson: "3"));
        await Writer.FlushAsync(CancellationToken.None);
        var before = commands.Total;

        await EvaluateAsync(new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.Ok, ValueJson: "3"));
        await Writer.FlushAsync(CancellationToken.None);

        commands.Total.Should().Be(before);
        ChangesOf(helper).Should().Equal(("0", "3"));
    }

    [Fact]
    public async Task A_status_that_changes_alone_is_stored_and_leaves_the_time_of_the_value()
    {
        var before = await ReadAsync(cluster.Silos[0], helper);

        await EvaluateAsync(new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.EvaluationError, "broken"));
        await Writer.FlushAsync(CancellationToken.None);

        var stored = await StoredAsync(helper);
        stored.LastEvaluationStatus.Should().Be(HelperEvaluationStatus.EvaluationError);
        stored.LastEvaluationDetail.Should().Be("broken");
        stored.UpdatedAtUtc.Should().BeCloseTo(before.UpdatedAtUtc, TimeSpan.FromMilliseconds(1));
        ChangesOf(helper).Should().BeEmpty();
    }

    [Fact]
    public async Task Several_changed_helpers_are_stored_by_one_statement_after_the_window()
    {
        var second = await SeedAsync(HelperType.Counter, "0");
        var third = await SeedAsync(HelperType.Counter, "0");
        await SetAsync(cluster.Silos[0], helper, "1");
        await SetAsync(cluster.Silos[0], second, "2");
        await SetAsync(cluster.Silos[0], third, "3");
        writes.Count.Should().Be(0);

        time.Advance(ChangeWindow);
        await Writer.Writing.WaitAsync(Generous);

        writes.Count.Should().Be(1);
        (await StoredAsync(helper)).ValueJson.Should().Be("1");
        (await StoredAsync(second)).ValueJson.Should().Be("2");
        (await StoredAsync(third)).ValueJson.Should().Be("3");
    }

    [Fact]
    public async Task A_value_set_again_is_emitted_again_and_the_changes_keep_their_order()
    {
        await SetAsync(cluster.Silos[0], helper, "5");
        await SetAsync(cluster.Silos[1], helper, "5");
        await SetAsync(cluster.Silos[0], helper, "6");

        ChangesOf(helper).Should().Equal(("0", "5"), ("5", "5"), ("5", "6"));
    }

    [Fact]
    public async Task An_increment_answers_the_new_value_clamps_and_emits_only_a_change()
    {
        var clamped = await SeedAsync(HelperType.Counter, "8", """{"min":0,"max":10}""");

        var first = await IncrementAsync(cluster.Silos[0], clamped, 1);
        var second = await IncrementAsync(cluster.Silos[0], clamped, 5);
        var third = await IncrementAsync(cluster.Silos[0], clamped, 5);

        (first.ValueJson, second.ValueJson, third.ValueJson).Should().Be(("9", "10", "10"));
        ChangesOf(clamped).Should().Equal(("8", "9"), ("9", "10"));
    }

    [Fact]
    public async Task An_increment_wraps_around()
    {
        var wrapping = await SeedAsync(HelperType.Counter, "0", """{"min":0,"max":4,"wrapAround":true}""");

        for (var index = 0; index < 7; index++)
        {
            await IncrementAsync(cluster.Silos[0], wrapping, 1);
        }

        (await ReadAsync(cluster.Silos[0], wrapping)).ValueJson.Should().Be("2");
    }

    [Fact]
    public async Task Increments_made_from_two_replicas_at_once_give_their_sum()
    {
        await ReadAsync(cluster.Silos[0], helper);
        await Task.WhenAll(Enumerable.Range(0, 100)
            .Select(index => IncrementAsync(cluster.Silos[index % 2], helper, 1)));

        (await ReadAsync(cluster.Silos[1], helper)).ValueJson.Should().Be("100");
        await cluster.StopAsync(cluster.Silos[0]);
        (await StoredAsync(helper)).ValueJson.Should().Be("100");
    }

    [Fact]
    public async Task A_value_that_does_not_fit_and_an_increment_of_no_counter_are_answered()
    {
        var flag = await SeedAsync(HelperType.Boolean, "false");
        var grain = cluster.Silos[0].Grains.GetGrain<IHelperGrain>(flag);

        (await grain.SetAsync("7")).Should().BeOfType<HelperAnswer.InvalidValue>();
        (await grain.IncrementAsync(1)).Should().BeOfType<HelperAnswer.NotACounter>();
        ChangesOf(flag).Should().BeEmpty();
    }

    [Fact]
    public async Task The_next_activation_on_another_replica_answers_the_value_set_on_a_stopped_one()
    {
        var survivor = cluster.Silos[0];
        HelperReading? reading = null;
        var stopping = await cluster.AddSiloAsync(new SiloSetup
        {
            Clock = time,
            Services = services =>
            {
                services.AddSingleton<IAfterSiloStop>(new AfterTheSilo(
                    async () => reading = await ReadAsync(survivor, helper)));
                Compose(services);
            },
            ServicesOfSilo = ComposeSilo,
        });
        await SetAsync(stopping, helper, "7");

        await cluster.StopAsync(stopping);

        reading!.ValueJson.Should().Be("7");
    }

    [Fact]
    public async Task A_type_change_refuses_the_row_of_the_old_type_and_ends_that_grain()
    {
        await SetAsync(cluster.Silos[0], helper, "5");
        await using (var database = Open())
        {
            await database.Helpers.Where(row => row.Id == helper).ExecuteUpdateAsync(set => set
                .SetProperty(row => row.Type, HelperType.Number)
                .SetProperty(row => row.ValueJson, "1.5")
                .SetProperty(row => row.ValueVersion, row => row.ValueVersion + Helper.ValueVersionLeap));
        }

        await Writer.FlushAsync(CancellationToken.None);

        (await StoredAsync(helper)).ValueJson.Should().Be("1.5");
        await Spin.UntilAsync(
            async () => (await ReadAsync(cluster.Silos[0], helper)).Type == HelperType.Number, Generous);
        (await ReadAsync(cluster.Silos[0], helper)).ValueJson.Should().Be("1.5");
    }

    [Fact]
    public async Task A_helper_removed_under_its_grain_is_answered_unknown_after_the_next_store()
    {
        await SetAsync(cluster.Silos[0], helper, "5");
        await using (var database = Open())
        {
            await database.Helpers.Where(row => row.Id == helper).ExecuteDeleteAsync();
        }

        await Writer.FlushAsync(CancellationToken.None);

        var grain = cluster.Silos[0].Grains.GetGrain<IHelperGrain>(helper);
        await Spin.UntilAsync(async () => await grain.ReadAsync() is HelperAnswer.Unknown, Generous);
    }

    [Fact]
    public async Task A_reset_cancels_the_running_pass_and_the_next_activation_gives_higher_versions()
    {
        var first = await ReadAsync(cluster.Silos[0], helper);
        await RequestAsync(cluster.Silos[0], helper);
        var running = await evaluator.NextAsync();

        await cluster.Silos[0].Grains.GetGrain<IHelperGrain>(helper).ResetAsync();

        running.Cancelled.IsCancellationRequested.Should().BeTrue();
        (await ReadAsync(cluster.Silos[0], helper)).Version.Should().BeGreaterThan(first.Version);
    }

    [Fact]
    public async Task An_unknown_helper_is_answered_unknown_and_its_grain_is_not_kept()
    {
        var later = Guid.NewGuid();
        var grain = cluster.Silos[0].Grains.GetGrain<IHelperGrain>(later);
        (await grain.ReadAsync()).Should().BeOfType<HelperAnswer.Unknown>();

        await SeedAsync(HelperType.Counter, "4", id: later);

        await Spin.UntilAsync(async () => await grain.ReadAsync() is HelperAnswer.Held, Generous);
    }

    [Fact]
    public async Task An_evaluation_running_at_a_reset_is_made_up_for_by_the_next_activation()
    {
        var derived = await SeedExpressionAsync();
        await ReadAsync(cluster.Silos[0], derived);
        var running = await evaluator.NextAsync();

        await cluster.Silos[0].Grains.GetGrain<IHelperGrain>(derived).ResetAsync();
        await ReadAsync(cluster.Silos[0], derived);

        running.Cancelled.IsCancellationRequested.Should().BeTrue();
        var next = await evaluator.NextAsync();
        next.Helper.Should().Be(derived);
        next.Ends(TimeSpan.Zero);
    }

    [Fact]
    public async Task An_evaluation_waiting_for_its_debounce_at_a_reset_is_made_up_for_by_the_next_activation()
    {
        var derived = await SeedExpressionAsync();
        await ReadAsync(cluster.Silos[0], derived);
        (await evaluator.NextAsync()).Ends(Debounce);
        await RequestAsync(cluster.Silos[0], derived);
        evaluator.TryNext(out _).Should().BeFalse("the debounce has not passed");

        await cluster.Silos[0].Grains.GetGrain<IHelperGrain>(derived).ResetAsync();
        await ReadAsync(cluster.Silos[0], derived);

        (await evaluator.NextAsync()).Ends(TimeSpan.Zero);
    }

    [Fact]
    public async Task An_evaluation_dropped_by_a_refusal_is_made_up_for_by_the_next_activation()
    {
        var derived = await SeedExpressionAsync();
        var claimed = await ReadAsync(cluster.Silos[0], derived);
        var running = await evaluator.NextAsync();

        await cluster.Silos[0].Grains.GetGrain<IHelperGrain>(derived).RefusedAsync(claimed.Version + 1);
        await ReadAsync(cluster.Silos[0], derived);

        var next = await evaluator.NextAsync();
        running.Cancelled.IsCancellationRequested.Should().BeTrue();
        next.Ends(TimeSpan.Zero);
    }

    [Fact]
    public async Task An_activation_of_a_helper_without_an_expression_evaluates_nothing()
    {
        await ReadAsync(cluster.Silos[0], helper);

        evaluator.TryNext(out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_refusal_of_a_version_not_above_the_claimed_one_leaves_the_grain()
    {
        var claimed = await ReadAsync(cluster.Silos[0], helper);
        var set = await SetAsync(cluster.Silos[0], helper, "7");

        await cluster.Silos[0].Grains.GetGrain<IHelperGrain>(helper).RefusedAsync(claimed.Version);

        var read = await ReadAsync(cluster.Silos[0], helper);
        (read.ValueJson, read.Version).Should().Be(("7", set.Version));
    }

    [Fact]
    public async Task A_config_that_the_view_brings_later_bounds_a_set_without_a_reset()
    {
        var bounded = await SeedAsync(HelperType.Number, "0");
        await ReadAsync(cluster.Silos[0], bounded);
        var grain = cluster.Silos[0].Grains.GetGrain<IHelperGrain>(bounded);
        (await grain.SetAsync("7")).Should().BeOfType<HelperAnswer.Held>();

        Publish(new HelperRow(bounded, "bounded", null, Type: HelperType.Number, ConfigJson: """{"max":5}"""));

        (await grain.SetAsync("7")).Should().BeOfType<HelperAnswer.InvalidValue>();
    }

    [Fact]
    public async Task An_activation_works_with_its_row_until_the_view_holds_another_record()
    {
        var derived = await SeedExpressionAsync();
        var before = new HelperRow(
            derived, "before", null, "0", Type: HelperType.ExpressionDerived, ResultType: "Int");
        Publish(before);

        await ReadAsync(cluster.Silos[0], derived);
        var first = await evaluator.NextAsync();
        first.Definition.ExpressionBody.Should().Be("1 + 2");
        first.Ends(TimeSpan.Zero);

        Publish(before with { ExpressionBody = "2 + 3" });
        await RequestAsync(cluster.Silos[0], derived);

        var second = await evaluator.NextAsync();
        second.Definition.ExpressionBody.Should().Be("2 + 3");
        second.Ends(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_request_after_the_view_holds_another_result_type_ends_the_grain_and_the_next_one_takes_the_row()
    {
        var derived = await SeedExpressionAsync();
        var claimed = await ReadAsync(cluster.Silos[0], derived);
        (await evaluator.NextAsync()).Ends(TimeSpan.Zero);
        await using (var database = Open())
        {
            await database.Helpers.Where(row => row.Id == derived).ExecuteUpdateAsync(set => set
                .SetProperty(row => row.ResultType, "String")
                .SetProperty(row => row.ExpressionBody, "\"text\""));
        }

        Publish(new HelperRow(
            derived, "other", null, "\"text\"", Type: HelperType.ExpressionDerived, ResultType: "String"));
        await RequestAsync(cluster.Silos[0], derived);

        await Spin.UntilAsync(
            async () => (await ReadAsync(cluster.Silos[0], derived)).Version > claimed.Version, Generous);
        var next = await evaluator.NextAsync();
        (next.Definition.ExpressionBody, next.Definition.ResultType).Should().Be(("\"text\"", "String"));
        next.Ends(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_record_of_another_type_does_not_lend_its_config_to_the_held_one()
    {
        var bounded = await SeedAsync(HelperType.Number, "0");
        await ReadAsync(cluster.Silos[0], bounded);

        Publish(new HelperRow(bounded, "bounded", null, Type: HelperType.Counter, ConfigJson: """{"max":5}"""));

        (await SetAsync(cluster.Silos[0], bounded, "7")).Type.Should().Be(HelperType.Number);
    }

    [Fact]
    public async Task A_helper_that_is_only_read_answers_its_new_type_after_the_request_that_follows_a_reload()
    {
        await SetAsync(cluster.Silos[0], helper, "5");
        await Writer.FlushAsync(CancellationToken.None);
        await using (var database = Open())
        {
            await database.Helpers.Where(row => row.Id == helper).ExecuteUpdateAsync(set => set
                .SetProperty(row => row.Type, HelperType.Number)
                .SetProperty(row => row.ValueJson, "1.5"));
        }

        Publish(new HelperRow(helper, "helper", null, Type: HelperType.Number));
        await RequestAsync(cluster.Silos[0], helper);

        await Spin.UntilAsync(
            async () => (await ReadAsync(cluster.Silos[0], helper)).Type == HelperType.Number, Generous);
        (await ReadAsync(cluster.Silos[0], helper)).ValueJson.Should().Be("1.5");
    }

    [Fact]
    public async Task A_change_taken_on_a_stopping_replica_is_announced_by_the_caller()
    {
        var owner = cluster.Silos[0];
        var caller = cluster.Silos[1];
        var values = new GrainHelperValues(
            caller.Main.GetRequiredService<IBackendCluster>(),
            caller.Main.GetRequiredService<InfrastructureDeviceStateFeed>(),
            NullLogger<GrainHelperValues>.Instance);
        await ReadAsync(owner, helper);

        await values.SetAsync(helper, "1", CancellationToken.None);

        ChangesOn(owner).Should().Equal(("0", "1"));
        ChangesOn(caller).Should().BeEmpty();
        owner.Main.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        await values.SetAsync(helper, "2", CancellationToken.None);
        await values.IncrementAsync(helper, 3, CancellationToken.None);

        ChangesOn(caller).Should().Equal(("1", "2"), ("2", "5"));
        ChangesOn(owner).Should().Equal(("0", "1"));
    }

    [Fact]
    public async Task A_set_value_is_pushed_to_browsers_without_a_database_command()
    {
        var claimed = await ReadAsync(cluster.Silos[0], helper);
        var before = commands.Total;

        var set = await SetAsync(cluster.Silos[0], helper, "7");

        var message = pushed.Of(helper).Should().ContainSingle().Subject;
        (message.ValueJson, message.Version).Should().Be(("7", set.Version));
        message.Version.Should().BeGreaterThan(claimed.Version);
        commands.Total.Should().Be(before);
    }

    [Fact]
    public async Task A_push_names_the_device_the_helper_is_attached_to_at_that_moment()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await ReadAsync(cluster.Silos[0], helper);

        Publish(new HelperRow(helper, "helper", first, Type: HelperType.Counter));
        await SetAsync(cluster.Silos[0], helper, "1");
        Publish(new HelperRow(helper, "helper", second, Type: HelperType.Counter));
        await SetAsync(cluster.Silos[0], helper, "2");

        pushed.DevicesOf(helper).Should().Equal(first, second);
    }

    [Fact]
    public async Task A_change_of_the_status_alone_is_pushed_to_browsers()
    {
        var derived = await SeedExpressionAsync();
        await ReadAsync(cluster.Silos[0], derived);

        (await evaluator.NextAsync()).End.SetResult(
            new HelperEvaluation(TimeSpan.Zero, HelperEvaluationStatus.EvaluationError, "no such device"));

        var message = await pushed.NextAsync().WaitAsync(Generous);
        (message.Id, message.ValueJson, message.LastEvaluationStatus, message.LastEvaluationDetail)
            .Should().Be((derived, "null", nameof(HelperEvaluationStatus.EvaluationError), "no such device"));
        ChangesOf(derived).Should().BeEmpty();
    }

    private void Publish(HelperRow row) => view.Publish(HelperState.Load([row], []));

    private HelperValueWriter Writer => cluster.Silos[0].Main.GetRequiredService<HelperValueWriter>();

    private (string Previous, string Next)[] ChangesOf(Guid id) =>
        [.. changes.Where(change => change.Helper == id).Select(change => (change.Previous, change.Next))];

    private (string Previous, string Next)[] ChangesOn(ClusterSilo silo) =>
        [.. changes.Where(change => change.Silo == silo.Name).Select(change => (change.Previous, change.Next))];

    private async Task EvaluateAsync(HelperEvaluation evaluation)
    {
        await RequestAsync(cluster.Silos[0], helper);
        var pass = await evaluator.NextAsync();
        await RequestAsync(cluster.Silos[0], helper);
        pass.End.SetResult(evaluation);
        (await evaluator.NextAsync()).Ends(TimeSpan.Zero);
    }

    private static Task RequestAsync(ClusterSilo silo, Guid helperId, DateTimeOffset? lateReportAtUtc = null) =>
        silo.Grains.GetGrain<IHelperGrain>(helperId).InputsChangedAsync(lateReportAtUtc is null ? null : Sensor, lateReportAtUtc);

    private static async Task<HelperReading> ReadAsync(ClusterSilo silo, Guid helperId) =>
        Held(await silo.Grains.GetGrain<IHelperGrain>(helperId).ReadAsync());

    private static async Task<HelperReading> SetAsync(ClusterSilo silo, Guid helperId, string valueJson) =>
        Held(await silo.Grains.GetGrain<IHelperGrain>(helperId).SetAsync(valueJson));

    private static async Task<HelperReading> IncrementAsync(ClusterSilo silo, Guid helperId, long delta) =>
        Held(await silo.Grains.GetGrain<IHelperGrain>(helperId).IncrementAsync(delta));

    private static HelperReading Held(HelperAnswer answer) => answer.Should().BeOfType<HelperAnswer.Held>().Subject.Reading;

    private ReeveDbContext Open() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(cluster.ConnectionString).UseTimescaleDb().Options);

    private async Task<Helper> StoredAsync(Guid id)
    {
        await using var database = Open();
        return await database.Helpers.AsNoTracking().SingleAsync(row => row.Id == id);
    }

    private async Task<Guid> SeedAsync(HelperType type, string valueJson, string configJson = "{}", Guid? id = null)
    {
        var helperId = id ?? Guid.NewGuid();
        await using var database = Open();
        database.Helpers.Add(new Helper(
            helperId, type, $"h{helperId:N}", "Helper", valueJson, configJson, null, user, time.GetUtcNow()));
        await database.SaveChangesAsync();
        return helperId;
    }

    private async Task<Guid> SeedExpressionAsync()
    {
        var id = Guid.NewGuid();
        await using var database = Open();
        var derived = new Helper(
            id, HelperType.ExpressionDerived, $"h{id:N}", "Helper", "null", "{}", null, user, time.GetUtcNow(),
            resultType: "Int");
        derived.SetExpression("1 + 2", 0, time.GetUtcNow());
        database.Helpers.Add(derived);
        await database.SaveChangesAsync();
        return id;
    }

    private void Compose(IServiceCollection services)
    {
        services.AddLogging();
        DeviceRows.AddDatabase(services, DeviceRows.Pooled(cluster.ConnectionString), commands, writes);
        services.AddHelperValueWriter();
        services.AddSingleton<IConfigView<HelperState>>(view);
        services.AddSingleton<ISystemClock>(new TestClock(time.GetUtcNow()));
        services.AddSingleton<IHelperRealtimeNotifier>(pushed);
        var runs = Substitute.For<IMachineRunStore>();
        runs.FindWaitersAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MachineRunWaiter>>([]));
        services.AddSingleton(runs);
        services.AddBackendSiloService<IMachineRunStore>();
        services.AddOptions<WorkflowRunGrainOptions>();
        services.TryAddSingleton<TimeProvider>(time);
        services.AddSingleton<WorkflowRunCalls>();
        services.AddBackendSiloService<WorkflowRunCalls>();
    }

    private void ComposeSilo(IServiceCollection services, string silo)
    {
        services.AddSingleton<IHelperEvaluator>(new EvaluatorOfSilo(silo, evaluator));
        services.AddBackendSiloService<IHelperEvaluator>();
        services.AddSingleton(_ =>
        {
            var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
            feed.Subscribe((snapshot, _) =>
            {
                if (HelperEventState.TryParse(snapshot.StateJson, out var state))
                {
                    changes.Enqueue((silo, snapshot.LogicalDeviceId, state!.PreviousValue, state.NewValue));
                    times.Enqueue((state.NewValue, snapshot.SourceTimestampUtc));
                }

                return Task.CompletedTask;
            });
            return feed;
        });
    }

    private sealed record Pass(
        string Silo, HelperDefinition Definition, TaskCompletionSource<HelperEvaluation> End,
        CancellationToken Cancelled)
    {
        public Guid Helper => Definition.Id;

        public void Ends(TimeSpan debounce) => End.SetResult(new HelperEvaluation(debounce));
    }

    private sealed class EvaluatorOfSilo(string silo, ScriptedEvaluator evaluator) : IHelperEvaluator
    {
        public Task<HelperEvaluation> EvaluateAsync(HelperDefinition helper, CancellationToken cancellationToken) =>
            evaluator.EvaluateAsync(silo, helper, cancellationToken);
    }

    private sealed class ScriptedEvaluator
    {
        private readonly Channel<Pass> passes = Channel.CreateUnbounded<Pass>();

        public async Task<HelperEvaluation> EvaluateAsync(
            string silo, HelperDefinition helper, CancellationToken cancellationToken)
        {
            var pass = new Pass(
                silo, helper,
                new TaskCompletionSource<HelperEvaluation>(TaskCreationOptions.RunContinuationsAsynchronously),
                cancellationToken);
            await passes.Writer.WriteAsync(pass, CancellationToken.None);
            return await pass.End.Task.WaitAsync(cancellationToken);
        }

        public async Task<Pass> NextAsync() => await passes.Reader.ReadAsync().AsTask().WaitAsync(Generous);

        public bool TryNext(out Pass? pass) => passes.Reader.TryRead(out pass);
    }

    private sealed class PushedToBrowsers : IHelperRealtimeNotifier
    {
        private readonly ConcurrentQueue<HelperValueChangedEvent> all = new();
        private readonly Channel<HelperValueChangedEvent> next = Channel.CreateUnbounded<HelperValueChangedEvent>();
        private readonly ConcurrentQueue<(Guid Helper, Guid? Device)> attachments = new();

        public void ValueChanged(Guid? attachedDeviceId, HelperValueChangedEvent change)
        {
            attachments.Enqueue((change.Id, attachedDeviceId));
            all.Enqueue(change);
            next.Writer.TryWrite(change);
        }

        public HelperValueChangedEvent[] Of(Guid helperId) => [.. all.Where(change => change.Id == helperId)];

        public Guid?[] DevicesOf(Guid helperId) =>
            [.. attachments.Where(pushedFor => pushedFor.Helper == helperId).Select(pushedFor => pushedFor.Device)];

        public Task<HelperValueChangedEvent> NextAsync() => next.Reader.ReadAsync().AsTask();
    }

    private sealed class AfterTheSilo(Func<Task> work) : IAfterSiloStop
    {
        public Task AfterSiloStopAsync(CancellationToken cancellationToken) => work();
    }

    private sealed class HelperWrites : DbCommandInterceptor
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("WITH reported", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref count);
            }

            return ValueTask.FromResult(result);
        }
    }
}
