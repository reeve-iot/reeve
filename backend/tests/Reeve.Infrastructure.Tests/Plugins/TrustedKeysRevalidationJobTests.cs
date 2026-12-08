using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Cluster;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Units;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class TrustedKeysRevalidationJobTests : IDisposable
{
    private static readonly string KeyA = Convert.ToBase64String(Enumerable.Repeat((byte)1, 1952).ToArray());
    private static readonly string KeyB = Convert.ToBase64String(Enumerable.Repeat((byte)2, 1952).ToArray());

    private readonly Dictionary<(string, string), string> settings = [];
    private readonly IInstalledSignatureRevalidator revalidator = Substitute.For<IInstalledSignatureRevalidator>();
    private readonly FakeClusterBus bus = new();
    private readonly ServiceProvider provider;
    private int calls;
    private int readFailures;
    private TrustedKeysConfig effective = new([new TrustedKeyEntry(KeyA, "reeve", null)], []);

    public TrustedKeysRevalidationJobTests()
    {
        revalidator.RevalidateAsync(Arg.Any<TrustedKeysConfig>(), Arg.Any<CancellationToken>()).Returns(3);
        var store = Substitute.For<IRuntimeSettingsStore>();
        store.GetAsync<string>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(settings.TryGetValue((call.ArgAt<string>(0), call.ArgAt<string>(1)), out var value) ? value : null));
        store.SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                settings[(call.ArgAt<string>(0), call.ArgAt<string>(1))] = call.ArgAt<string>(2);
                return Task.CompletedTask;
            });
        provider = new ServiceCollection().AddSingleton(store).AddSingleton(revalidator).BuildServiceProvider();
    }

    public void Dispose() => provider.Dispose();

    private ITrustedKeysRevalidationLedger Ledger() =>
        new RuntimeSettingsTrustedKeysRevalidationLedger(provider.GetRequiredService<IServiceScopeFactory>());

    private readonly TrustedKeysLogRecorder logs = new();

    private TrustedKeysRevalidationJob Job(TimeProvider? time = null, ITrustedKeysRevalidationSignal? signal = null)
    {
        var source = Substitute.For<ITrustedKeysSource>();
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Interlocked.Decrement(ref readFailures) >= 0
                ? Task.FromException<TrustedKeysConfig>(new IOException("database"))
                : Task.FromResult(effective));
        return new TrustedKeysRevalidationJob(
            provider.GetRequiredService<IServiceScopeFactory>(), source, Ledger(),
            signal ?? new TrustedKeysRevalidationSignal(time ?? TimeProvider.System, bus), time ?? TimeProvider.System,
            logs.For<TrustedKeysRevalidationJob>());
    }

    private static Task UntilAsync(Func<bool> condition, string because) => CountingTime.UntilAsync(condition, because);

    private static Task<bool> PassAsync(TrustedKeysRevalidationJob job, TestOwnedContext? owner = null) =>
        job.RunOnceAsync(owner ?? new TestOwnedContext(TrustedKeysRevalidationJob.Key), CancellationToken.None);

    [Fact]
    public async Task The_first_pass_revalidates_against_the_list_it_hashed_and_later_passes_over_the_same_list_do_nothing()
    {
        var job = Job();

        (await PassAsync(job)).Should().BeTrue();
        (await PassAsync(job)).Should().BeFalse();
        (await PassAsync(Job())).Should().BeFalse("a new owner reads the stored hash and does not revalidate again");

        await revalidator.Received(1).RevalidateAsync(effective, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_changed_list_is_revalidated_once_and_a_change_of_a_note_only_is_not_a_change()
    {
        var job = Job();
        await PassAsync(job);

        effective = new TrustedKeysConfig([new TrustedKeyEntry(KeyA, "reeve", "a new note")], []);
        (await PassAsync(job)).Should().BeFalse();

        effective = new TrustedKeysConfig([new TrustedKeyEntry(KeyA, "reeve", null)], [KeyB]);
        (await PassAsync(job)).Should().BeTrue();
        (await PassAsync(job)).Should().BeFalse();

        await revalidator.Received(2).RevalidateAsync(Arg.Any<TrustedKeysConfig>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_revalidation_leaves_the_hash_so_the_next_pass_retries()
    {
        var job = Job();
        revalidator.RevalidateAsync(Arg.Any<TrustedKeysConfig>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new IOException("disk")), Task.FromResult(1));

        var failing = () => PassAsync(job);
        await failing.Should().ThrowAsync<IOException>();
        (await PassAsync(job)).Should().BeTrue();
        (await PassAsync(job)).Should().BeFalse();
    }

    [Fact]
    public async Task A_replica_that_lost_the_kind_neither_revalidates_nor_records_the_hash()
    {
        var owner = new TestOwnedContext(TrustedKeysRevalidationJob.Key);
        owner.Revoke();

        var pass = () => PassAsync(Job(), owner);

        await pass.Should().ThrowAsync<OwnershipLostException>();
        await revalidator.DidNotReceiveWithAnyArgs().RevalidateAsync(default!, default);
        settings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_loses_the_kind_while_revalidating_does_not_record_the_hash()
    {
        var owner = new TestOwnedContext(TrustedKeysRevalidationJob.Key);
        revalidator.RevalidateAsync(Arg.Any<TrustedKeysConfig>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                owner.Revoke();
                return Task.FromResult(3);
            });

        var pass = () => PassAsync(Job(), owner);

        await pass.Should().ThrowAsync<OwnershipLostException>();
        settings.Should().BeEmpty("the verdicts of a replica that no longer owns the kind are not the recorded ones");
    }

    [Fact]
    public async Task A_table_write_recorded_after_the_declared_lists_makes_the_next_declared_pass_revalidate()
    {
        var declared = effective;
        (await PassAsync(Job())).Should().BeTrue();

        await Ledger().RecordAsync(new TrustedKeysConfig([new TrustedKeyEntry(KeyB, null, null)], []), CancellationToken.None);
        effective = declared;

        (await PassAsync(Job())).Should().BeTrue("the verdicts last recorded reflect the rows, not the declared lists");
        await revalidator.Received(2).RevalidateAsync(declared, Arg.Any<CancellationToken>());
    }

    private void FailTheFirst(int failures) =>
        revalidator.RevalidateAsync(Arg.Any<TrustedKeysConfig>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref calls) <= failures
                ? Task.FromException<int>(new IOException("disk"))
                : Task.FromResult(1));

    [Fact]
    public async Task A_failure_that_recurs_on_the_same_list_backs_off_and_a_new_list_runs_at_once()
    {
        FailTheFirst(3);
        var time = new CountingTime();
        var run = new OwnedJobRun<TrustedKeysRevalidationJob>(Job(time), time, TrustedKeysRevalidationJob.Key);
        await UntilAsync(() => Volatile.Read(ref calls) == 1 && time.Timers == 1, "the first pass failed and the loop waits");

        time.Advance(TrustedKeysRevalidationJob.Interval);
        await UntilAsync(() => Volatile.Read(ref calls) == 2 && time.Timers == 2, "the retry after the first backoff ran and failed");

        time.Advance(TrustedKeysRevalidationJob.Interval);
        await UntilAsync(() => time.Timers == 3, "a tick inside the doubled backoff was skipped");
        Volatile.Read(ref calls).Should().Be(2, "the same list is not retried before its backoff is over");

        time.Advance(TrustedKeysRevalidationJob.Interval);
        await UntilAsync(() => Volatile.Read(ref calls) == 3 && time.Timers == 4, "the backoff ended and the third failure doubled it again");

        effective = new TrustedKeysConfig([new TrustedKeyEntry(KeyA, "reeve", null)], [KeyB]);
        time.Advance(TrustedKeysRevalidationJob.Interval);
        await UntilAsync(() => Volatile.Read(ref calls) == 4 && time.Timers == 5, "a new list does not wait for the backoff of the old one");
        (await Ledger().HoldsAsync(effective, CancellationToken.None)).Should().BeTrue("the pass recorded the hash of the list it revalidated");

        await run.LoseAsync();
        TrustedKeysRevalidationJob.DelayAfter(1000).Should().Be(TrustedKeysRevalidationJob.MaxBackoff);
    }

    [Fact]
    public async Task A_new_list_that_fails_is_retried_after_the_first_backoff_not_after_the_one_of_the_old_list()
    {
        FailTheFirst(3);
        var time = new CountingTime();
        var run = new OwnedJobRun<TrustedKeysRevalidationJob>(Job(time), time, TrustedKeysRevalidationJob.Key);
        await UntilAsync(() => Volatile.Read(ref calls) == 1 && time.Timers == 1, "the first pass failed");
        time.Advance(TrustedKeysRevalidationJob.Interval);
        await UntilAsync(() => Volatile.Read(ref calls) == 2 && time.Timers == 2, "the retry failed and doubled the backoff");

        effective = new TrustedKeysConfig([new TrustedKeyEntry(KeyA, "reeve", null)], [KeyB]);
        time.Advance(TrustedKeysRevalidationJob.Interval);
        await UntilAsync(() => Volatile.Read(ref calls) == 3 && time.Timers == 3, "the new list failed once");

        time.Advance(TrustedKeysRevalidationJob.Interval);
        await UntilAsync(() => Volatile.Read(ref calls) == 4 && time.Timers == 4, "the new list waited only the first backoff");

        await run.LoseAsync();
    }

    [Fact]
    public async Task A_failed_read_of_the_list_does_not_lengthen_the_backoff_of_a_later_failing_pass()
    {
        readFailures = 2;
        FailTheFirst(1);
        var time = new CountingTime();
        var run = new OwnedJobRun<TrustedKeysRevalidationJob>(Job(time), time, TrustedKeysRevalidationJob.Key);
        await UntilAsync(() => time.Timers == 1, "the first read failed");
        time.Advance(TrustedKeysRevalidationJob.Interval);
        await UntilAsync(() => time.Timers == 2, "the second read failed");

        time.Advance(TrustedKeysRevalidationJob.Interval);
        await UntilAsync(() => Volatile.Read(ref calls) == 1 && time.Timers == 3, "the pass failed once");

        time.Advance(TrustedKeysRevalidationJob.Interval);
        await UntilAsync(() => Volatile.Read(ref calls) == 2 && time.Timers == 4, "the retry came after the first backoff");

        await run.LoseAsync();
    }

    [Fact]
    public async Task A_wake_from_this_replica_or_a_peer_runs_a_pass_without_waiting_for_the_interval()
    {
        var time = new CountingTime();
        var signal = new TrustedKeysRevalidationSignal(time, bus);
        var run = new OwnedJobRun<TrustedKeysRevalidationJob>(Job(time, signal), time, TrustedKeysRevalidationJob.Key);
        await UntilAsync(() => time.Timers == 1 && revalidator.ReceivedCalls().Count() == 1, "the first pass ran");

        effective = new TrustedKeysConfig([new TrustedKeyEntry(KeyA, "reeve", null)], [KeyB]);
        signal.Request();
        await UntilAsync(() => revalidator.ReceivedCalls().Count() == 2 && time.Timers == 2, "a local request started a pass");

        effective = new TrustedKeysConfig([], [KeyB]);
        await bus.DeliverAsync(ClusterChannels.TrustedKeysRevalidationRequested, new ClusterSignal());
        await UntilAsync(() => revalidator.ReceivedCalls().Count() == 3 && time.Timers == 3, "a request made on a peer started a pass");

        await run.LoseAsync();
        bus.HandlerCount(ClusterChannels.TrustedKeysRevalidationRequested).Should().Be(0, "a replica that lost the kind stops listening");
    }

    [Fact]
    public async Task A_replica_that_loses_the_kind_mid_loop_stops_without_waiting_for_another_round()
    {
        var time = new CountingTime();
        var owner = new TestOwnedContext(TrustedKeysRevalidationJob.Key);
        owner.Revoke();

        var run = Job(time).RunAsync(owner, CancellationToken.None);

        await UntilAsync(() => run.IsCompleted, "a replica that lost the kind leaves the loop at once");
        time.Timers.Should().Be(0, "it does not park for another interval");
        await revalidator.DidNotReceiveWithAnyArgs().RevalidateAsync(default!, default);
    }

    [Fact]
    public void The_delay_of_no_failure_is_the_plain_interval()
    {
        TrustedKeysRevalidationJob.DelayAfter(0).Should().Be(TrustedKeysRevalidationJob.Interval);
        TrustedKeysRevalidationJob.DelayAfter(-1).Should().Be(TrustedKeysRevalidationJob.Interval);
    }

    [Fact]
    public async Task A_failed_read_is_warned_about_with_the_delay_of_the_next_read()
    {
        readFailures = 1;
        var time = new CountingTime();
        var run = new OwnedJobRun<TrustedKeysRevalidationJob>(Job(time), time, TrustedKeysRevalidationJob.Key);
        await UntilAsync(() => time.Timers == 1, "the failed read was followed by a wait");

        var warning = logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Exception.Should().BeOfType<IOException>();
        warning.Values.Should().ContainKey("Delay").WhoseValue.Should().Be(TrustedKeysRevalidationJob.Interval);

        await run.LoseAsync();
    }

    [Fact]
    public async Task A_failed_revalidation_is_warned_about_with_the_backoff_before_the_same_list_is_retried()
    {
        FailTheFirst(1);
        var time = new CountingTime();
        var run = new OwnedJobRun<TrustedKeysRevalidationJob>(Job(time), time, TrustedKeysRevalidationJob.Key);
        await UntilAsync(() => time.Timers == 1, "the failed pass was followed by a wait");

        var warning = logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Exception.Should().BeOfType<IOException>();
        warning.Values.Should().ContainKey("Delay").WhoseValue.Should().Be(TrustedKeysRevalidationJob.DelayAfter(1));

        await run.LoseAsync();
    }

    [Fact]
    public async Task A_completed_revalidation_is_logged_with_the_number_of_instances_it_covered()
    {
        (await PassAsync(Job())).Should().BeTrue();

        var info = logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Information).Subject;
        info.Values.Should().ContainKey("Revalidated").WhoseValue.Should().Be(3);
    }

    [Fact]
    public void A_request_is_sent_to_the_peers_as_well_as_woken_locally()
    {
        new TrustedKeysRevalidationSignal(TimeProvider.System, bus).Request();

        bus.Published.Should().ContainSingle(sent => sent.Channel == ClusterChannels.TrustedKeysRevalidationRequested);
    }
}
