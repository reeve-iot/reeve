using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Cameras;

public sealed class PooledSignalSinkTests
{
    private static CameraSignal Candidate(int number) => new(CameraSignalKind.Candidate, Candidate: $"c{number}");

    private static PooledBinding NewBinding() =>
        new(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), PoolReplicaId.New(), Substitute.For<IPluginHostServices>());

    private static PooledSignalSink NewSink(ICameraSignalSink inner, PooledBinding binding, FakeTimeProvider? time = null, RecordingLogger? logger = null) =>
        new(inner, binding, time ?? new FakeTimeProvider(), logger ?? new RecordingLogger());

    private const int EarlyPumpChances = 64;

    private static async Task LetAnEarlyPumpRunAsync()
    {
        for (var round = 0; round < EarlyPumpChances; round++)
        {
            await Task.Run(() => Thread.Yield());
        }
    }

    [Fact]
    public async Task Signals_reach_the_inner_sink_in_the_order_they_were_offered()
    {
        var inner = new RecordingSignalSink();
        var sink = NewSink(inner, NewBinding());
        for (var number = 0; number < 20; number++)
        {
            sink.Offer(Candidate(number));
        }

        sink.Activate();
        await inner.WaitForAsync(20);

        inner.Raised.Select(signal => signal.Candidate).Should().Equal(Enumerable.Range(0, 20).Select(number => $"c{number}"));
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task Offering_returns_while_the_inner_sink_is_parked()
    {
        var inner = new RecordingSignalSink { Park = new TaskCompletionSource() };
        var sink = NewSink(inner, NewBinding());
        sink.Activate();
        sink.Offer(Candidate(0));
        await inner.WaitForAsync(1);

        sink.Offer(Candidate(1));
        sink.Offer(Candidate(2));

        inner.Raised.Should().HaveCount(1);
        inner.Park.SetResult();
        await inner.WaitForAsync(3);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task The_two_hundred_and_fifty_seventh_waiting_signal_is_dropped_with_one_warning_for_the_session()
    {
        var inner = new RecordingSignalSink();
        var logger = new RecordingLogger();
        var sink = NewSink(inner, NewBinding(), logger: logger);
        for (var number = 0; number < PooledSignalSink.MaxQueued + 5; number++)
        {
            sink.Offer(new CameraSignal(CameraSignalKind.Candidate, Candidate: $"secret-candidate-{number}"));
        }

        sink.Activate();
        await inner.WaitForAsync(PooledSignalSink.MaxQueued);
        sink.Offer(Candidate(1000));
        await inner.WaitForAsync(PooledSignalSink.MaxQueued + 1);

        inner.Raised.Select(signal => signal.Candidate).Take(PooledSignalSink.MaxQueued)
            .Should().Equal(Enumerable.Range(0, PooledSignalSink.MaxQueued).Select(number => $"secret-candidate-{number}"));
        inner.Raised.Last().Candidate.Should().Be("c1000");
        var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        warnings.Should().ContainSingle();
        warnings[0].Message.Should().NotContain("secret-candidate");
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task Nothing_reaches_the_inner_sink_before_the_sink_is_activated()
    {
        var inner = new RecordingSignalSink();
        var sink = NewSink(inner, NewBinding());

        sink.Offer(Candidate(0));
        sink.Offer(Candidate(1));
        await LetAnEarlyPumpRunAsync();

        inner.Raised.Should().BeEmpty();
        sink.Activate().Should().BeTrue();
        await inner.WaitForAsync(2);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task A_sink_disposed_before_it_was_activated_hands_over_nothing()
    {
        var inner = new RecordingSignalSink();
        var binding = NewBinding();
        var sink = NewSink(inner, binding);
        sink.Offer(Candidate(0));

        await sink.DisposeAsync();
        sink.Activate().Should().BeFalse();
        binding.End();
        await LetAnEarlyPumpRunAsync();

        inner.Raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sink_ended_for_loss_and_disposed_before_it_was_activated_is_not_activated()
    {
        var inner = new RecordingSignalSink();
        var binding = NewBinding();
        var sink = NewSink(inner, binding);

        binding.End();
        await sink.DisposeAsync();

        sink.Activate().Should().BeFalse();
        await LetAnEarlyPumpRunAsync();
        inner.Raised.Should().BeEmpty();
    }

    [Fact]
    public async Task Ending_for_loss_raises_one_end_and_nothing_after_it()
    {
        var inner = new RecordingSignalSink { Park = new TaskCompletionSource() };
        var sink = NewSink(inner, NewBinding());
        sink.Activate();
        sink.Offer(Candidate(0));
        await inner.WaitForAsync(1);

        sink.EndForLoss();
        sink.EndForLoss();
        sink.Offer(Candidate(1));
        inner.Park.SetResult();
        await inner.WaitForAsync(2);
        await sink.DisposeAsync();

        inner.Raised.Select(signal => signal.Kind).Should().Equal(CameraSignalKind.Candidate, CameraSignalKind.End);
        inner.Raised[1].EndReason.Should().Be(CameraEndReason.Unknown);
        inner.Raised.Select(signal => signal.Candidate).Should().NotContain("c1");
    }

    [Fact]
    public async Task An_end_for_loss_is_accepted_on_a_full_queue()
    {
        var inner = new RecordingSignalSink();
        var sink = NewSink(inner, NewBinding());
        for (var number = 0; number < PooledSignalSink.MaxQueued; number++)
        {
            sink.Offer(Candidate(number));
        }

        sink.EndForLoss();
        sink.Activate();
        await inner.WaitForAsync(PooledSignalSink.MaxQueued + 1);

        inner.Raised.Last().Kind.Should().Be(CameraSignalKind.End);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task A_binding_that_ends_raises_the_end_through_the_sink_s_own_registration()
    {
        var inner = new RecordingSignalSink();
        var binding = NewBinding();
        var sink = NewSink(inner, binding);
        sink.Activate();

        binding.End();
        await inner.WaitForAsync(1);

        inner.Raised.Should().ContainSingle().Which.Kind.Should().Be(CameraSignalKind.End);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task A_sink_built_on_a_binding_that_already_ended_holds_the_end_for_its_activation()
    {
        var inner = new RecordingSignalSink();
        var binding = NewBinding();
        binding.End();
        var sink = NewSink(inner, binding);

        inner.Raised.Should().BeEmpty();
        sink.Activate();
        await inner.WaitForAsync(1);

        inner.Raised.Single().Kind.Should().Be(CameraSignalKind.End);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task Disposing_an_activated_sink_raises_nothing_and_still_hands_over_what_was_queued()
    {
        var inner = new RecordingSignalSink { Park = new TaskCompletionSource() };
        var binding = NewBinding();
        var sink = NewSink(inner, binding);
        sink.Activate();
        sink.Offer(Candidate(0));
        await inner.WaitForAsync(1);
        sink.Offer(Candidate(1));
        sink.Offer(Candidate(2));

        await sink.DisposeAsync().AsTask().GuardedAsync("the dispose to return while the inner sink is parked");
        sink.Offer(Candidate(3));
        binding.End();
        inner.Park.SetResult();
        await inner.WaitForAsync(3);

        inner.Raised.Select(signal => signal.Candidate).Should().Equal("c0", "c1", "c2");
    }

    [Fact]
    public async Task The_pump_of_a_disposed_sink_whose_inner_sink_never_returns_ends_after_the_close_bound()
    {
        var time = new FakeTimeProvider();
        var inner = new RecordingSignalSink { Never = true };
        var sink = NewSink(inner, NewBinding(), time);
        sink.Activate();
        sink.Offer(Candidate(0));
        await inner.WaitForAsync(1);

        await sink.DisposeAsync();
        inner.Cancelled.IsCompleted.Should().BeFalse();
        time.Advance(PooledWebRtcSession.CloseBound - TimeSpan.FromMilliseconds(1));
        inner.Cancelled.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));

        await inner.Cancelled.GuardedAsync("the parked raise to be cancelled at the close bound");
    }

    [Fact]
    public async Task An_inner_sink_that_throws_does_not_stop_the_pump()
    {
        var inner = new RecordingSignalSink { ThrowOn = signal => signal.Candidate == "c1" };
        var logger = new RecordingLogger();
        var sink = NewSink(inner, NewBinding(), logger: logger);
        sink.Activate();

        sink.Offer(Candidate(0));
        sink.Offer(Candidate(1));
        sink.Offer(Candidate(2));
        await inner.WaitForAsync(3);

        inner.Raised.Select(signal => signal.Candidate).Should().Equal("c0", "c1", "c2");
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning);
        await sink.DisposeAsync();
    }
}
