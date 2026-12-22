using System.Data.Common;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.Reconciling;

public sealed class DeviceReconcilerTests
{
    private static readonly Guid DeviceA = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid DeviceB = Guid.Parse("00000000-0000-0000-0000-0000000000b2");

    private static ReconcileContext Context(bool fullLoad, IReadOnlySet<string>? hints, object? previous) =>
        new(DeviceReconciler.Type, head: 1, passNumber: 1, attempt: 1, fullLoad, hints, previous,
            Substitute.For<DbTransaction>(), _ => throw new InvalidOperationException("no snapshot session"));

    private static DeviceState Previous() => DeviceState.Load([]);

    private static DeviceReconciler Reconciler(
        DeviceAccessChangeSource? changes = null, MatterBridgeStateSignal? matter = null) =>
        new(new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>()),
            changes ?? new DeviceAccessChangeSource(), matter ?? new MatterBridgeStateSignal());

    private static DeviceState StateOf(params Guid[] devices) =>
        DeviceState.Load([.. devices.Select(id => new DeviceRow(id, "Device", "Light", null, []))]);

    [Fact]
    public void The_empty_hint_of_a_removed_source_is_skipped()
    {
        var hinted = DeviceReconciler.HintedDevices(Context(false, new HashSet<string> { "", DeviceA.ToString() }, Previous()));

        hinted.Should().BeEquivalentTo(new[] { DeviceA });
    }

    [Fact]
    public void Only_the_empty_hint_yields_an_empty_set_so_no_query_is_made()
    {
        DeviceReconciler.HintedDevices(Context(false, new HashSet<string> { "" }, Previous())).Should().BeEmpty();
    }

    [Fact]
    public void A_hint_that_is_not_a_device_id_is_refused()
    {
        var act = () => DeviceReconciler.HintedDevices(Context(false, new HashSet<string> { "not-a-guid" }, Previous()));

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("not-a-guid");
    }

    [Fact]
    public void A_full_load_or_missing_hints_or_previous_loads_everything()
    {
        var hints = new HashSet<string> { DeviceA.ToString() };

        DeviceReconciler.HintedDevices(Context(true, hints, Previous())).Should().BeNull();
        DeviceReconciler.HintedDevices(Context(false, null, Previous())).Should().BeNull();
        DeviceReconciler.HintedDevices(Context(false, hints, null)).Should().BeNull();
        DeviceReconciler.HintedDevices(Context(false, hints, new object())).Should().BeNull();
    }

    [Fact]
    public void A_pass_that_adds_or_removes_a_device_tells_access_subscribers()
    {
        var changes = new DeviceAccessChangeSource();
        var told = 0;
        using var subscription = changes.Subscribe(() => told++);
        var reconciler = Reconciler(changes);
        var store = new FakeGenerationStore();

        var added = StateOf(DeviceA, DeviceB);
        reconciler.ResultOf(added, StateOf(DeviceA)).Deferred!(store.Publish((DeviceReconciler.Type, added)), CancellationToken.None);
        told.Should().Be(1, "a device appeared");

        var removed = StateOf(DeviceA);
        reconciler.ResultOf(removed, added).Deferred!(store.Publish((DeviceReconciler.Type, removed)), CancellationToken.None);
        told.Should().Be(2, "a device left");

        var first = StateOf(DeviceA);
        reconciler.ResultOf(first, previous: null).Deferred!(store.Publish((DeviceReconciler.Type, first)), CancellationToken.None);
        told.Should().Be(3, "the first state introduces every id");
    }

    [Fact]
    public void Every_generation_requests_a_matter_rebuild_even_when_it_was_superseded_or_no_id_changed()
    {
        var matter = new MatterBridgeStateSignal();
        var raised = 0;
        using var subscription = matter.Subscribe(() => raised++);
        var reconciler = Reconciler(matter: matter);
        var store = new FakeGenerationStore();
        var older = StateOf(DeviceA);
        var olderGeneration = store.Publish((DeviceReconciler.Type, older));
        var newer = StateOf(DeviceA);
        store.Publish((DeviceReconciler.Type, newer));

        reconciler.ResultOf(older, previous: StateOf(DeviceA)).Deferred!(olderGeneration, CancellationToken.None);
        reconciler.ResultOf(newer, previous: older).Deferred!(store.Current!, CancellationToken.None);

        raised.Should().Be(2, "a superseded generation and an unchanged id set both still ask for a rebuild");
    }

    [Fact]
    public void A_failing_access_subscriber_cannot_skip_the_matter_rebuild_request()
    {
        var changes = new DeviceAccessChangeSource();
        using var failing = changes.Subscribe(() => throw new InvalidOperationException("subscriber"));
        var matter = new MatterBridgeStateSignal();
        var raised = 0;
        using var subscription = matter.Subscribe(() => raised++);
        var reconciler = Reconciler(changes, matter);
        var current = StateOf(DeviceB);
        var generation = new FakeGenerationStore().Publish((DeviceReconciler.Type, current));

        Action work = () => _ = reconciler.ResultOf(current, StateOf(DeviceA)).Deferred!(generation, CancellationToken.None);

        work.Should().Throw<AggregateException>();
        raised.Should().Be(1);
    }

    [Fact]
    public void A_failing_access_subscriber_and_a_failing_matter_subscriber_both_surface()
    {
        var changes = new DeviceAccessChangeSource();
        using var failing = changes.Subscribe(() => throw new InvalidOperationException("access"));
        var matter = new MatterBridgeStateSignal();
        using var matterFailing = matter.Subscribe(() => throw new TimeoutException("matter"));
        var reconciler = Reconciler(changes, matter);
        var current = StateOf(DeviceB);
        var generation = new FakeGenerationStore().Publish((DeviceReconciler.Type, current));

        Action work = () => _ = reconciler.ResultOf(current, StateOf(DeviceA)).Deferred!(generation, CancellationToken.None);

        var thrown = work.Should().Throw<AggregateException>().Which;
        thrown.InnerExceptions.Select(e => e.GetType()).Should().BeEquivalentTo([typeof(InvalidOperationException), typeof(TimeoutException)]);
    }

    [Fact]
    public void A_same_count_device_swap_tells_access_subscribers()
    {
        var changes = new DeviceAccessChangeSource();
        var told = 0;
        using var subscription = changes.Subscribe(() => told++);
        var reconciler = Reconciler(changes);
        var previous = StateOf(DeviceA);
        var current = StateOf(DeviceB);
        var generation = new FakeGenerationStore().Publish((DeviceReconciler.Type, current));

        reconciler.ResultOf(current, previous).Deferred!(generation, CancellationToken.None);

        told.Should().Be(1);
    }

    [Fact]
    public void A_pass_that_only_renames_tells_nobody()
    {
        var changes = new DeviceAccessChangeSource();
        var told = 0;
        using var subscription = changes.Subscribe(() => told++);
        var reconciler = Reconciler(changes);
        var renamed = DeviceState.Load([new DeviceRow(DeviceA, "Renamed", "Light", null, [])]);
        var generation = new FakeGenerationStore().Publish((DeviceReconciler.Type, renamed));

        reconciler.ResultOf(renamed, StateOf(DeviceA)).Deferred!(generation, CancellationToken.None);

        told.Should().Be(0);
    }

    [Fact]
    public void An_id_change_is_told_even_when_a_newer_generation_replaced_it()
    {
        var changes = new DeviceAccessChangeSource();
        var told = 0;
        using var subscription = changes.Subscribe(() => told++);
        var reconciler = Reconciler(changes);
        var store = new FakeGenerationStore();
        var older = StateOf(DeviceA, DeviceB);
        var generation = store.Publish((DeviceReconciler.Type, older));
        store.Publish((DeviceReconciler.Type, StateOf(DeviceB)));

        reconciler.ResultOf(older, StateOf(DeviceA)).Deferred!(generation, CancellationToken.None);

        told.Should().Be(1, "only the state that introduced the id change tells");
    }
}
