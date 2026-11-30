using System.Threading.Channels;
using AwesomeAssertions;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Tests;

public sealed class DynamicShortcutPlanTests
{
    private static readonly Guid Kitchen = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Hall = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Bedroom = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Garage = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Attic = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid Shed = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private static readonly ShortcutCandidateDevice[] SixAccessible =
    [
        new(Kitchen, "Kitchen lamp"),
        new(Hall, "Hall light"),
        new(Bedroom, "Bedroom heater"),
        new(Garage, "Garage door"),
        new(Attic, "Attic sensor"),
        new(Shed, "Shed socket"),
    ];

    [Fact]
    public void More_than_four_favourites_keep_only_the_first_four_in_favourites_order()
    {
        var plan = DynamicShortcutPlan.Create([Shed, Attic, Garage, Bedroom, Hall, Kitchen], SixAccessible);

        plan.Entries.Select(entry => entry.DeviceId).Should().Equal(Shed, Attic, Garage, Bedroom);
        plan.Entries.Select(entry => entry.RankIndex).Should().Equal(0, 1, 2, 3);
        plan.RemoveAll.Should().BeFalse();
        plan.DisablePinned.Should().BeFalse();
    }

    [Fact]
    public void The_platform_maximum_lowers_the_cap_below_four()
    {
        var plan = DynamicShortcutPlan.Create([Shed, Attic, Garage, Bedroom], SixAccessible, platformMaxShortcutCount: 2);

        plan.Entries.Select(entry => entry.DeviceId).Should().Equal(Shed, Attic);
    }

    [Fact]
    public void A_generous_platform_maximum_does_not_raise_the_cap_above_four()
    {
        var plan = DynamicShortcutPlan.Create([Shed, Attic, Garage, Bedroom, Hall, Kitchen], SixAccessible, platformMaxShortcutCount: 10);

        plan.Entries.Should().HaveCount(4);
    }

    [Fact]
    public void A_platform_maximum_of_zero_yields_no_shortcuts_at_all()
    {
        var plan = DynamicShortcutPlan.Create([Shed, Attic], SixAccessible, platformMaxShortcutCount: 0);

        plan.Entries.Should().BeEmpty();
        plan.RemoveAll.Should().BeFalse();
    }

    [Fact]
    public void A_favourite_missing_from_the_accessible_list_is_dropped_and_the_rest_close_the_gap()
    {
        var revoked = Guid.Parse("99999999-9999-9999-9999-999999999999");

        var plan = DynamicShortcutPlan.Create([Kitchen, revoked, Hall], SixAccessible);

        plan.Entries.Select(entry => entry.DeviceId).Should().Equal(Kitchen, Hall);
        plan.Entries.Select(entry => entry.RankIndex).Should().Equal(0, 1);
    }

    [Fact]
    public void A_revoked_favourite_does_not_consume_one_of_the_four_slots()
    {
        var revoked = Guid.Parse("99999999-9999-9999-9999-999999999999");

        var plan = DynamicShortcutPlan.Create([revoked, Kitchen, Hall, Bedroom, Garage], SixAccessible);

        plan.Entries.Select(entry => entry.DeviceId).Should().Equal(Kitchen, Hall, Bedroom, Garage);
    }

    [Fact]
    public void An_empty_accessible_list_yields_no_shortcuts()
    {
        var plan = DynamicShortcutPlan.Create([Kitchen, Hall], []);

        plan.Entries.Should().BeEmpty();
    }

    [Fact]
    public void A_repeated_favourite_id_produces_one_shortcut_at_its_first_position()
    {
        var plan = DynamicShortcutPlan.Create([Kitchen, Hall, Kitchen, Bedroom], SixAccessible);

        plan.Entries.Select(entry => entry.DeviceId).Should().Equal(Kitchen, Hall, Bedroom);
    }

    [Fact]
    public void A_duplicated_accessible_entry_does_not_duplicate_the_shortcut()
    {
        ShortcutCandidateDevice[] accessible = [new(Kitchen, "Kitchen lamp"), new(Kitchen, "Kitchen lamp (stale)")];

        var plan = DynamicShortcutPlan.Create([Kitchen], accessible);

        plan.Entries.Should().ContainSingle();
        plan.Entries[0].ShortLabel.Should().Be("Kitchen lamp");
    }

    [Fact]
    public void Both_labels_are_the_friendly_name_verbatim_however_long_it_is()
    {
        var longName = new string('x', 96) + " lamp";
        var plan = DynamicShortcutPlan.Create([Kitchen], [new ShortcutCandidateDevice(Kitchen, longName)]);

        plan.Entries[0].ShortLabel.Should().Be(longName);
        plan.Entries[0].LongLabel.Should().Be(longName);
    }

    [Fact]
    public void A_device_with_a_blank_friendly_name_is_dropped_rather_than_given_an_empty_label()
    {
        var plan = DynamicShortcutPlan.Create([Kitchen, Hall], [new ShortcutCandidateDevice(Kitchen, "   "), new ShortcutCandidateDevice(Hall, "Hall light")]);

        plan.Entries.Select(entry => entry.DeviceId).Should().Equal(Hall);
    }

    [Fact]
    public void A_gang_favourite_carries_its_channel_index_into_the_target_id()
    {
        var plan = DynamicShortcutPlan.Create([Kitchen], [new ShortcutCandidateDevice(Kitchen, "Kitchen socket gang 2", ChannelIndex: 2)]);

        plan.Entries[0].ChannelIndex.Should().Be(2);
        plan.Entries[0].TargetId.Should().Be($"{Kitchen}:ch2");
    }

    [Fact]
    public void A_whole_device_favourite_targets_the_bare_guid()
    {
        var plan = DynamicShortcutPlan.Create([Kitchen], [new ShortcutCandidateDevice(Kitchen, "Kitchen lamp")]);

        plan.Entries[0].ChannelIndex.Should().BeNull();
        plan.Entries[0].TargetId.Should().Be(Kitchen.ToString());
    }

    [Fact]
    public void Two_gangs_of_one_device_are_two_shortcuts_with_distinct_target_ids()
    {
        ShortcutCandidateDevice[] accessible =
        [
            new(Kitchen, "Left gang", ChannelIndex: 1),
            new(Kitchen, "Right gang", ChannelIndex: 2),
        ];

        var plan = DynamicShortcutPlan.Create([Kitchen], accessible);

        plan.Entries.Select(entry => entry.TargetId).Should().Equal($"{Kitchen}:ch1", $"{Kitchen}:ch2");
        plan.Entries.Select(entry => entry.RankIndex).Should().Equal(0, 1);
    }

    [Fact]
    public void Sign_out_is_the_empty_plan_plus_remove_all_and_disable_pinned()
    {
        var plan = DynamicShortcutPlan.SignedOut();

        plan.Entries.Should().BeEmpty();
        plan.RemoveAll.Should().BeTrue();
        plan.DisablePinned.Should().BeTrue();
        plan.DisabledMessage.Should().Be("Sign in to Reeve");
    }

    [Fact]
    public void A_signed_in_plan_with_no_favourites_is_not_a_sign_out_scrub()
    {
        var plan = DynamicShortcutPlan.Create([], SixAccessible);

        plan.Entries.Should().BeEmpty();
        plan.RemoveAll.Should().BeFalse();
        plan.DisablePinned.Should().BeFalse();
        plan.DisabledMessage.Should().BeNull();
    }

    [Fact]
    public async Task Rapid_favourites_writes_produce_a_single_push()
    {
        var delay = new ManualDelay();
        var builds = 0;
        var pushed = new List<DynamicShortcutPlan>();
        var favourites = new List<Guid> { Kitchen };

        var coalescer = new DynamicShortcutCoalescer(
            buildAsync: _ =>
            {
                Interlocked.Increment(ref builds);
                return Task.FromResult(DynamicShortcutPlan.Create(favourites.ToArray(), SixAccessible));
            },
            pushAsync: (plan, _) =>
            {
                lock (pushed) { pushed.Add(plan); }
                return Task.CompletedTask;
            },
            delayAsync: delay.WaitAsync);

        Task last = Task.CompletedTask;
        foreach (var id in new[] { Hall, Bedroom, Garage, Attic })
        {
            favourites.Add(id);
            last = coalescer.RequestAsync();
        }

        await delay.PumpUntilAsync(last);

        pushed.Should().ContainSingle("five rapid favourites writes must collapse into one launcher push");
        builds.Should().Be(1);
        pushed[0].Entries.Select(entry => entry.DeviceId).Should().Equal(Kitchen, Hall, Bedroom, Garage);
    }

    [Fact]
    public async Task A_later_write_after_the_window_closed_pushes_again()
    {
        var delay = new ManualDelay();
        var pushed = 0;
        var coalescer = new DynamicShortcutCoalescer(
            buildAsync: _ => Task.FromResult(DynamicShortcutPlan.Create([Kitchen], SixAccessible)),
            pushAsync: (_, _) => { Interlocked.Increment(ref pushed); return Task.CompletedTask; },
            delayAsync: delay.WaitAsync);

        await delay.PumpUntilAsync(coalescer.RequestAsync());
        pushed.Should().Be(1);

        await delay.PumpUntilAsync(coalescer.RequestAsync());
        pushed.Should().Be(2, "coalescing is a window, not a one-shot latch");
    }

    [Fact]
    public async Task The_sign_out_scrub_is_pushed_immediately_and_supersedes_a_pending_window()
    {
        var delay = new ManualDelay();
        var pushed = new List<DynamicShortcutPlan>();
        var coalescer = new DynamicShortcutCoalescer(
            buildAsync: _ => Task.FromResult(DynamicShortcutPlan.Create([Kitchen], SixAccessible)),
            pushAsync: (plan, _) =>
            {
                lock (pushed) { pushed.Add(plan); }
                return Task.CompletedTask;
            },
            delayAsync: delay.WaitAsync);

        var pending = coalescer.RequestAsync();

        await coalescer.PushNowAsync(DynamicShortcutPlan.SignedOut());
        pushed.Should().ContainSingle();
        pushed[0].RemoveAll.Should().BeTrue();

        await delay.PumpUntilAsync(pending);
        pushed.Should().ContainSingle("the superseded window must not resurrect the signed-in shortcuts");
        pushed[0].RemoveAll.Should().BeTrue();
    }

    private sealed class ManualDelay
    {
        private readonly Channel<TaskCompletionSource> _pending = Channel.CreateUnbounded<TaskCompletionSource>();

        public Task WaitAsync(TimeSpan window, CancellationToken ct)
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Writer.TryWrite(source);
            return source.Task;
        }

        public async Task PumpUntilAsync(Task task)
        {
            while (!task.IsCompleted)
            {
                var opened = _pending.Reader.WaitToReadAsync().AsTask();
                var first = await Task.WhenAny(task, opened).WaitAsync(TimeSpan.FromSeconds(10));
                if (first == task)
                {
                    break;
                }

                if (_pending.Reader.TryRead(out var next))
                {
                    next.SetResult();
                }
            }

            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
