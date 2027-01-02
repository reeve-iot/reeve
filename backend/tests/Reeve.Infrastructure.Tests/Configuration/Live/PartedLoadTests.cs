using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Configuration.Live;

public sealed class PartedLoadTests
{
    private readonly Dictionary<Type, string> stored = new()
    {
        [typeof(First)] = "first",
        [typeof(Second)] = "second",
        [typeof(Third)] = "third",
    };

    private readonly ConfigSnapshot<Rows, Rows> snapshot;
    private TaskCompletionSource? held;
    private TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Type? failing;
    private bool inSnapshot;

    public PartedLoadTests()
    {
        var parts = new ConfigParts<object, Rows>(
            new Rows(string.Empty, string.Empty, string.Empty),
            Part<First>((rows, value) => rows with { First = value }),
            Part<Second>((rows, value) => rows with { Second = value }),
            Part<Third>((rows, value) => rows with { Third = value }));
        var load = new PartedLoad<object, Rows>(parts, (read, snapshotted, ct) =>
        {
            inSnapshot = snapshotted;
            return read(null!, ct);
        });
        snapshot = new ConfigSnapshot<Rows, Rows>(
            ConfigGroup.Access, load.LoadAsync, (rows, _) => rows, TimeProvider.System,
            NullLogger<ConfigSnapshot<Rows, Rows>>.Instance);
    }

    [Fact]
    public async Task The_first_load_reads_everything()
    {
        await ReloadAsync(typeof(First));

        snapshot.Current.Should().Be(new Rows("first", "second", "third"));
    }

    [Fact]
    public async Task A_change_reads_the_parts_that_name_it_and_keeps_the_others()
    {
        await ReloadAsync();
        StoreAnew();

        await ReloadAsync(typeof(First), typeof(Third));

        snapshot.Current.Should().Be(new Rows("first new", "second", "third new"));
    }

    [Fact]
    public async Task A_change_no_part_names_reads_everything()
    {
        await ReloadAsync();
        StoreAnew();

        await ReloadAsync(typeof(First), typeof(string));

        snapshot.Current.Should().Be(new Rows("first new", "second new", "third new"));
    }

    [Fact]
    public async Task A_failed_partial_load_keeps_the_state_and_the_next_one_reads_everything()
    {
        await ReloadAsync();
        StoreAnew();
        failing = typeof(Second);

        await ReloadAsync(typeof(First), typeof(Second)).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        snapshot.Current.Should().Be(new Rows("first", "second", "third"));
        failing = null;
        await ReloadAsync(typeof(First));

        snapshot.Current.Should().Be(new Rows("first new", "second new", "third new"));
    }

    [Fact]
    public async Task Only_a_read_of_one_part_goes_without_a_snapshot()
    {
        await ReloadAsync();
        inSnapshot.Should().BeTrue();

        await ReloadAsync(typeof(Second));
        inSnapshot.Should().BeFalse();

        await ReloadAsync(typeof(Second), typeof(Third));
        inSnapshot.Should().BeTrue();
    }

    [Fact]
    public async Task Reloads_that_wait_together_read_the_parts_of_all_of_them()
    {
        await ReloadAsync();
        held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = ReloadAsync(typeof(First));
        await entered.Task.Guarded();
        StoreAnew();
        var second = ReloadAsync(typeof(Second));
        var third = ReloadAsync(typeof(Third));

        held.SetResult();
        await Task.WhenAll(running, second, third).Guarded();

        snapshot.Current.Should().Be(new Rows("first", "second new", "third new"));
    }

    private Task ReloadAsync() => snapshot.ReloadAsync(CancellationToken.None).Guarded();

    private Task ReloadAsync(params Type[] changed) =>
        snapshot.ReloadAsync(changed.ToHashSet(), CancellationToken.None).Guarded();

    private void StoreAnew()
    {
        foreach (var entity in stored.Keys.ToList())
        {
            stored[entity] += " new";
        }
    }

    private ConfigPart<object, Rows> Part<TEntity>(Func<Rows, string, Rows> keep) =>
        new([typeof(TEntity)], async (_, rows, _) =>
        {
            if (failing == typeof(TEntity))
            {
                throw new InvalidOperationException("no database");
            }

            var value = stored[typeof(TEntity)];
            entered.TrySetResult();
            if (held is { } gate)
            {
                await gate.Task;
            }

            return keep(rows, value);
        });

    private sealed record First;

    private sealed record Second;

    private sealed record Third;

    private sealed record Rows(string First, string Second, string Third);
}
