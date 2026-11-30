using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginTypeActivationGateTests
{
    [Fact]
    public async Task A_type_has_one_holder_at_a_time_and_the_next_waiter_enters_when_it_leaves()
    {
        var gate = new PluginTypeActivationGate();
        var first = await gate.EnterAsync("acme.driver", CancellationToken.None);

        var second = gate.EnterAsync("acme.driver", CancellationToken.None).AsTask();

        second.IsCompleted.Should().BeFalse();
        first.Dispose();
        using var held = await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Different_types_are_held_at_once()
    {
        var gate = new PluginTypeActivationGate();

        using var a = await gate.EnterAsync("acme.a", CancellationToken.None);
        var b = gate.EnterAsync("acme.b", CancellationToken.None);

        b.IsCompletedSuccessfully.Should().BeTrue();
        (await b).Dispose();
    }

    [Fact]
    public async Task Case_and_padding_fold_to_one_key()
    {
        var gate = new PluginTypeActivationGate();
        using var held = await gate.EnterAsync("Acme.Driver", CancellationToken.None);

        var other = gate.EnterAsync("  acme.driver ", CancellationToken.None);

        other.IsCompleted.Should().BeFalse();
        held.Dispose();
        (await other.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
    }

    [Fact]
    public async Task A_cancelled_waiter_leaves_the_gate_usable_and_the_count_clean()
    {
        var gate = new PluginTypeActivationGate();
        var first = await gate.EnterAsync("acme.driver", CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var cancelled = gate.EnterAsync("acme.driver", cts.Token).AsTask();
        cts.Cancel();

        await ((Func<Task>)(() => cancelled)).Should().ThrowAsync<OperationCanceledException>();
        first.Dispose();

        (await gate.EnterAsync("acme.driver", CancellationToken.None)).Dispose();
        gate.TrackedTypeCount.Should().Be(0);
    }

    [Fact]
    public async Task Disposing_a_holder_twice_releases_once()
    {
        var gate = new PluginTypeActivationGate();
        var first = await gate.EnterAsync("acme.driver", CancellationToken.None);
        var second = gate.EnterAsync("acme.driver", CancellationToken.None).AsTask();

        first.Dispose();
        first.Dispose();
        using var held = await second.WaitAsync(TimeSpan.FromSeconds(10));
        var third = gate.EnterAsync("acme.driver", CancellationToken.None);

        third.IsCompleted.Should().BeFalse();
        held.Dispose();
        (await third.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
    }
}
