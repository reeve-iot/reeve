using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Configuration.Live;

public sealed class ConfigSnapshotTests
{
    private readonly ObservedTime time = new();
    private readonly ScriptedLoads loads = new();
    private readonly ConfigSnapshot<int[], Numbers> snapshot;
    private int changes;

    public ConfigSnapshotTests()
    {
        snapshot = loads.Snapshot(ConfigGroup.Devices, time);
        snapshot.Changed += () => changes++;
    }

    [Fact]
    public async Task Reloads_asked_for_during_a_load_share_one_load_that_begins_after_it()
    {
        var before = snapshot.ReloadAsync(CancellationToken.None);
        var first = await loads.NextAsync();
        var writer = snapshot.ReloadAsync(CancellationToken.None);
        var otherWriter = snapshot.ReloadAsync(CancellationToken.None);

        loads.Started.Should().Be(1);
        first.SetResult([1]);
        await before.Guarded();
        var second = await loads.NextAsync();
        writer.IsCompleted.Should().BeFalse("the load it could have joined began before the call");
        second.SetResult([2]);
        await Task.WhenAll(writer, otherWriter).Guarded();

        snapshot.Current.Values.Should().Equal(2);
        loads.Started.Should().Be(2);
    }

    [Fact]
    public async Task Reloads_that_wait_together_join_what_changed()
    {
        await LoadAsync(1);
        var running = snapshot.ReloadAsync(new HashSet<Type> { typeof(int) }, CancellationToken.None);
        var first = await loads.NextAsync();
        var writer = snapshot.ReloadAsync(new HashSet<Type> { typeof(string) }, CancellationToken.None);
        var other = snapshot.ReloadAsync(new HashSet<Type> { typeof(Guid) }, CancellationToken.None);

        first.SetResult([2]);
        await running.Guarded();
        (await loads.NextAsync()).SetResult([3]);
        await Task.WhenAll(writer, other).Guarded();

        loads.Asked[^1].Should().BeEquivalentTo([typeof(string), typeof(Guid)]);
    }

    [Fact]
    public async Task One_reload_of_everything_makes_the_joined_load_read_everything()
    {
        await LoadAsync(1);
        var running = snapshot.ReloadAsync(CancellationToken.None);
        var first = await loads.NextAsync();
        var partial = snapshot.ReloadAsync(new HashSet<Type> { typeof(string) }, CancellationToken.None);
        var everything = snapshot.ReloadAsync(CancellationToken.None);

        first.SetResult([2]);
        await running.Guarded();
        (await loads.NextAsync()).SetResult([3]);
        await Task.WhenAll(partial, everything).Guarded();

        loads.Asked[^1].Should().BeNull();
    }

    [Fact]
    public async Task The_load_after_a_failed_one_reads_everything()
    {
        await LoadAsync(1);
        var failing = snapshot.ReloadAsync(new HashSet<Type> { typeof(int) }, CancellationToken.None);
        (await loads.NextAsync()).SetException(new InvalidOperationException("no database"));
        await failing.Invoking(task => task.Guarded()).Should().ThrowAsync<InvalidOperationException>().WithMessage("no database");

        var next = snapshot.ReloadAsync(new HashSet<Type> { typeof(string) }, CancellationToken.None);
        (await loads.NextAsync()).SetResult([2]);
        await next.Guarded();

        loads.Asked[^1].Should().BeNull();
    }

    [Fact]
    public async Task A_caller_that_gives_up_leaves_the_load_to_the_others()
    {
        using var impatient = new CancellationTokenSource();
        var given = snapshot.ReloadAsync(impatient.Token);
        var load = await loads.NextAsync();
        var patient = snapshot.ReloadAsync(CancellationToken.None);

        await impatient.CancelAsync();
        await given.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        load.SetResult([1]);
        (await loads.NextAsync()).SetResult([2]);
        await patient.Guarded();

        snapshot.Current.Values.Should().Equal(2);
    }

    [Fact]
    public async Task Equal_rows_keep_the_state_object_and_tell_nobody()
    {
        await LoadAsync(1, 2);
        var state = snapshot.Current;

        await LoadAsync(1, 2);
        snapshot.Current.Should().BeSameAs(state);
        changes.Should().Be(1);

        await LoadAsync(1, 3);
        snapshot.Current.Should().NotBeSameAs(state);
        changes.Should().Be(2);
    }

    [Fact]
    public async Task Rows_held_in_tuples_are_compared_by_their_content()
    {
        var rows = new List<(Guid Id, string Name)> { (Guid.Empty, "kitchen") };
        var tuples = new ConfigSnapshot<List<(Guid Id, string Name)>, string>(
            ConfigGroup.Devices, (_, _) => Task.FromResult(rows), (loaded, _) => loaded[0].Name, time,
            NullLogger<ConfigSnapshot<List<(Guid Id, string Name)>, string>>.Instance);
        await tuples.ReloadAsync(CancellationToken.None).Guarded();

        rows[0] = (Guid.Empty, "hall");
        await tuples.ReloadAsync(CancellationToken.None).Guarded();

        tuples.Current.Should().Be("hall");
    }

    [Fact]
    public async Task A_build_gets_the_previous_state()
    {
        var next = 1;
        var sums = new ConfigSnapshot<int, string>(
            ConfigGroup.Devices, (_, _) => Task.FromResult(next), (row, previous) => $"{previous}{row}", time,
            NullLogger<ConfigSnapshot<int, string>>.Instance);
        await sums.ReloadAsync(CancellationToken.None).Guarded();

        next = 2;
        await sums.ReloadAsync(CancellationToken.None).Guarded();

        sums.Current.Should().Be("12");
    }

    [Fact]
    public async Task A_failed_load_reaches_its_caller_and_keeps_the_old_state()
    {
        await LoadAsync(1);
        var failingSince = time.GetUtcNow();

        await FailAsync("no database");
        time.Advance(TimeSpan.FromSeconds(3));
        await FailAsync("still no database");

        snapshot.Current.Values.Should().Equal(1);
        snapshot.Status.Should().Be(new ConfigSnapshotStatus(true, 2, failingSince, "still no database"));
        await LoadAsync(1);
        snapshot.Status.Should().Be(new ConfigSnapshotStatus(true, 0, null, null));
        changes.Should().Be(1);
    }

    [Fact]
    public async Task A_group_that_never_loaded_names_itself_when_it_is_read()
    {
        await FailAsync("no database");

        snapshot.Invoking(view => view.Current).Should().Throw<ConfigurationNotLoadedException>().WithMessage("*Devices*");
        snapshot.TryGet().Should().BeNull();
        snapshot.Status.IsLoaded.Should().BeFalse();
    }

    [Fact]
    public async Task A_load_that_hangs_ends_after_fifteen_seconds()
    {
        var reload = snapshot.ReloadAsync(CancellationToken.None);
        await loads.NextAsync();

        time.Advance(TimeSpan.FromSeconds(15));

        await reload.Invoking(task => task.Guarded()).Should().ThrowAsync<OperationCanceledException>();
        snapshot.Status.FailedLoads.Should().Be(1);
    }

    [Fact]
    public async Task A_subscriber_that_throws_keeps_nobody_else_from_the_change()
    {
        var told = 0;
        snapshot.Changed += () => throw new InvalidOperationException("broken subscriber");
        snapshot.Changed += () => told++;

        await LoadAsync(1);

        told.Should().Be(1);
    }

    [Fact]
    public async Task Rows_that_build_the_same_state_tell_nobody()
    {
        var same = new ConfigSnapshot<int[], Numbers>(
            ConfigGroup.Devices, loads.LoadAsync, (rows, previous) => previous ?? new Numbers(rows), time,
            NullLogger<ConfigSnapshot<int[], Numbers>>.Instance);
        var told = 0;
        same.Changed += () => told++;

        foreach (var row in new[] { 1, 2 })
        {
            var reload = same.ReloadAsync(CancellationToken.None);
            (await loads.NextAsync()).SetResult([row]);
            await reload.Guarded();
        }

        told.Should().Be(1);
    }

    private async Task LoadAsync(params int[] rows)
    {
        var reload = snapshot.ReloadAsync(CancellationToken.None);
        (await loads.NextAsync()).SetResult(rows);
        await reload.Guarded();
    }

    private async Task FailAsync(string reason)
    {
        var reload = snapshot.ReloadAsync(CancellationToken.None);
        (await loads.NextAsync()).SetException(new InvalidOperationException(reason));
        await reload.Invoking(task => task.Guarded()).Should().ThrowAsync<InvalidOperationException>().WithMessage(reason);
    }
}
