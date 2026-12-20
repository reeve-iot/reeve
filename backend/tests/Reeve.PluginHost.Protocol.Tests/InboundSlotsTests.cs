using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class InboundSlotsTests
{
    private const int Limit = 3;

    private const int Names = 2;

    private readonly InboundSlots slots = new(Limit, Names);

    [Fact]
    public void A_caller_is_admitted_up_to_its_limit_and_refused_beyond_it()
    {
        var taken = Enumerable.Range(0, Limit).Select(_ => slots.Enter("silo-a")).ToList();

        taken.Should().AllBeOfType<InboundSlots.InboundAdmission.Taken>();
        slots.Enter("silo-a").Should().BeOfType<InboundSlots.InboundAdmission.Full>();
        slots.InFlight("silo-a").Should().Be(Limit);
    }

    [Fact]
    public void Every_caller_has_a_budget_of_its_own()
    {
        var first = Enumerable.Range(0, Limit).Select(_ => slots.Enter("silo-a")).ToList();

        var other = slots.Enter("silo-b");
        var unnamed = slots.Enter(null);

        other.Should().BeOfType<InboundSlots.InboundAdmission.Taken>();
        unnamed.Should().BeOfType<InboundSlots.InboundAdmission.Taken>();
        slots.InFlight("silo-a").Should().Be(Limit);
        slots.InFlight("silo-b").Should().Be(1);
        slots.InFlight(null).Should().Be(1);
    }

    [Fact]
    public void A_caller_without_a_name_shares_one_budget_with_every_other_unnamed_caller()
    {
        var unnamed = Enumerable.Range(0, Limit).Select(_ => slots.Enter(null)).ToList();

        slots.Enter(string.Empty).Should().BeOfType<InboundSlots.InboundAdmission.Full>();
        unnamed.Should().HaveCount(Limit);
    }

    [Fact]
    public void A_released_slot_is_taken_again_and_releasing_twice_frees_one_slot_only()
    {
        var held = Enumerable.Range(0, Limit).Select(_ => (InboundSlots.InboundAdmission.Taken)slots.Enter("silo-a")).ToList();

        held[0].Dispose();
        held[0].Dispose();

        slots.InFlight("silo-a").Should().Be(Limit - 1);
        slots.Enter("silo-a").Should().BeOfType<InboundSlots.InboundAdmission.Taken>();
        slots.Enter("silo-a").Should().BeOfType<InboundSlots.InboundAdmission.Full>();
    }

    [Fact]
    public void A_refusal_takes_no_slot()
    {
        var held = Enumerable.Range(0, Limit).Select(_ => (InboundSlots.InboundAdmission.Taken)slots.Enter("silo-a")).ToList();

        slots.Enter("silo-a");
        slots.Enter("silo-a");
        foreach (var taken in held)
        {
            taken.Dispose();
        }

        slots.InFlight("silo-a").Should().Be(0);
        slots.Tracked.Should().Be(0);
    }

    [Fact]
    public void A_caller_with_nothing_in_flight_leaves_no_entry_behind()
    {
        var a = (InboundSlots.InboundAdmission.Taken)slots.Enter("silo-a");
        var b = (InboundSlots.InboundAdmission.Taken)slots.Enter("silo-b");
        slots.Tracked.Should().Be(2);

        a.Dispose();

        slots.Tracked.Should().Be(1);
        b.Dispose();
        slots.Tracked.Should().Be(0);
    }

    [Fact]
    public void A_new_name_beyond_the_cap_is_refused_while_a_known_name_and_the_unnamed_caller_are_still_admitted()
    {
        var a = (InboundSlots.InboundAdmission.Taken)slots.Enter("silo-a");
        var b = (InboundSlots.InboundAdmission.Taken)slots.Enter("silo-b");

        slots.Enter("silo-c").Should().BeOfType<InboundSlots.InboundAdmission.NamesFull>();
        slots.Tracked.Should().Be(2);
        slots.Enter("silo-a").Should().BeOfType<InboundSlots.InboundAdmission.Taken>();
        slots.Enter(null).Should().BeOfType<InboundSlots.InboundAdmission.Taken>();
        slots.Enter("silo-d").Should().BeOfType<InboundSlots.InboundAdmission.NamesFull>();
        slots.Tracked.Should().Be(3);
        slots.InFlight("silo-c").Should().Be(0);
        a.Dispose();
        b.Dispose();
    }

    [Fact]
    public void A_name_freed_at_count_zero_gives_its_place_to_a_new_name()
    {
        var a = (InboundSlots.InboundAdmission.Taken)slots.Enter("silo-a");
        var b = (InboundSlots.InboundAdmission.Taken)slots.Enter("silo-b");
        slots.Enter("silo-c").Should().BeOfType<InboundSlots.InboundAdmission.NamesFull>();

        a.Dispose();

        slots.Enter("silo-c").Should().BeOfType<InboundSlots.InboundAdmission.Taken>();
        slots.Enter("silo-a").Should().BeOfType<InboundSlots.InboundAdmission.NamesFull>();
        b.Dispose();
    }

    [Fact]
    public void Default_slots_refuse_a_name_beyond_the_caller_name_cap()
    {
        var wide = new InboundSlots(Limit);
        var taken = Enumerable.Range(0, InboundSlots.MaxCallerNames).Select(index => wide.Enter("silo-" + index)).ToList();

        taken.Should().AllBeOfType<InboundSlots.InboundAdmission.Taken>();
        wide.Enter("silo-over").Should().BeOfType<InboundSlots.InboundAdmission.NamesFull>();
    }

    [Fact]
    public async Task Admissions_and_releases_from_many_threads_never_exceed_the_limit_and_end_with_nothing_tracked()
    {
        var peak = 0;
        var inside = 0;
        var workers = Enumerable.Range(0, 16).Select(index => Task.Run(() =>
        {
            for (var round = 0; round < 2000; round++)
            {
                if (slots.Enter("silo-" + (index % 2)) is InboundSlots.InboundAdmission.Taken taken)
                {
                    var now = Interlocked.Increment(ref inside);
                    InterlockedMax(ref peak, now);
                    Interlocked.Decrement(ref inside);
                    taken.Dispose();
                }
            }
        }));

        await Task.WhenAll(workers);

        peak.Should().BeLessThanOrEqualTo(2 * Limit);
        slots.Tracked.Should().Be(0);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
