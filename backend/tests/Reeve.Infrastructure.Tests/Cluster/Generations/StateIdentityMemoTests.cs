using System.Collections.Concurrent;
using AwesomeAssertions;
using Xunit;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Cluster.Generations;

public sealed class StateIdentityMemoTests
{
    private sealed record Input(int Value);
    private sealed record Result(Input First, Input Second);

    [Fact]
    public void Reuses_only_the_same_input_identities()
    {
        var builds = 0;
        var memo = new StateIdentityMemo<Input, Input, Result>((a, b) => { Interlocked.Increment(ref builds); return new(a, b); });
        var a = new Input(1);
        var b = new Input(2);
        memo.Get(a, b).Should().BeSameAs(memo.Get(a, b));
        memo.Get(new Input(1), b).Should().NotBeSameAs(memo.Get(a, b));
        builds.Should().Be(3);
    }

    [Fact]
    public void Rebuilds_when_only_the_second_input_identity_changes()
    {
        var builds = 0;
        var memo = new StateIdentityMemo<Input, Input, Result>((a, b) => { Interlocked.Increment(ref builds); return new(a, b); });
        var first = new Input(1);
        var second = new Input(2);
        var changedSecond = new Input(3);
        var original = memo.Get(first, second);
        var changed = memo.Get(first, changedSecond);

        changed.Should().NotBeSameAs(original);
        changed.First.Should().BeSameAs(first);
        changed.Second.Should().BeSameAs(changedSecond);
        memo.Get(first, changedSecond).Should().BeSameAs(changed);
        builds.Should().Be(2);
    }

    [Fact]
    public void Failed_build_is_not_cached()
    {
        var builds = 0;
        var memo = new StateIdentityMemo<Input, Input, Result>((a, b) => ++builds == 1 ? throw new InvalidOperationException() : new(a, b));
        var a = new Input(1);
        var b = new Input(2);
        memo.Invoking(m => m.Get(a, b)).Should().Throw<InvalidOperationException>();
        memo.Get(a, b).First.Should().BeSameAs(a);
        builds.Should().Be(2);
    }

    [Fact]
    public void Concurrent_readers_receive_results_for_their_inputs()
    {
        var memo = new StateIdentityMemo<Input, Input, Result>((a, b) => new(a, b));
        var inputs = Enumerable.Range(0, 3).Select(i => (new Input(i), new Input(i + 10))).ToArray();
        Parallel.For(0, 8, _ =>
        {
            for (var i = 0; i < 10000; i++)
            {
                var pair = inputs[i % inputs.Length];
                var result = memo.Get(pair.Item1, pair.Item2);
                result.First.Should().BeSameAs(pair.Item1);
                result.Second.Should().BeSameAs(pair.Item2);
            }
        });
    }
}
