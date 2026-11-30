using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Mutex;

public sealed class ClusterMutexLogLevelTests
{
    [Fact]
    public async Task A_passed_deadline_warns_with_the_key_and_the_reason()
    {
        var logger = new RecordingLogger();
        await using var rig = new MutexRig(logger: logger);
        rig.Slots.RenewScript = (_, _) => Task.FromResult(SlotRenewResult.Unknown);
        var mutex = await rig.AcquireAsync("leader-key");

        await rig.AdvanceAsync(TimeSpan.FromMinutes(2));
        await MutexRig.LostAsync(mutex);

        logger.Messages.Should().ContainSingle(m => m.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("leader-key").And.Contain("validity deadline");
    }

    [Theory]
    [InlineData(SlotRenewResult.Ended)]
    [InlineData(SlotRenewResult.NotServing)]
    public async Task A_refused_renewal_warns(SlotRenewResult answer)
    {
        var logger = new RecordingLogger();
        await using var rig = new MutexRig(logger: logger);
        rig.Slots.RenewScript = (_, _) => Task.FromResult(answer);
        var mutex = await rig.AcquireAsync("leader-key");

        await rig.TickAsync();
        await MutexRig.LostAsync(mutex);

        logger.Messages.Should().ContainSingle(m => m.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("leader-key").And.Contain(answer.ToString());
    }

    [Fact]
    public async Task A_fence_warns()
    {
        var logger = new RecordingLogger();
        await using var rig = new MutexRig(logger: logger);
        var mutex = await rig.AcquireAsync("k");

        rig.Phase.Set(ReplicaPhase.Fencing);
        await MutexRig.LostAsync(mutex);

        logger.Messages.Should().ContainSingle(m => m.Level == LogLevel.Warning).Which.Message.Should().Contain("Fencing");
    }

    [Theory]
    [InlineData(ReplicaPhase.Draining)]
    [InlineData(ReplicaPhase.Exited)]
    public async Task A_graceful_stop_does_not_warn(ReplicaPhase phase)
    {
        var logger = new RecordingLogger();
        await using var rig = new MutexRig(logger: logger);
        var mutex = await rig.AcquireAsync("k");

        rig.Phase.Set(phase);
        await MutexRig.LostAsync(mutex);

        logger.Messages.Should().NotContain(m => m.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_holder_disposing_it_does_not_warn()
    {
        var logger = new RecordingLogger();
        await using var rig = new MutexRig(logger: logger);
        var mutex = await rig.AcquireAsync("k");

        await mutex.DisposeAsync();

        logger.Messages.Should().NotContain(m => m.Level >= LogLevel.Warning);
    }
}
