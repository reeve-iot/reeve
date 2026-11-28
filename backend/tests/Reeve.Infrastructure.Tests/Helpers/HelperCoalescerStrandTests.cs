using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Helpers;
using Xunit;
using Xunit.Abstractions;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperCoalescerStrandTests
{
    private const long PrimedDelta = 5;
    private const long StrandedDelta = 7;
    private const long ExpectedTotal = PrimedDelta + StrandedDelta;

    private readonly ITestOutputHelper _out;

    public HelperCoalescerStrandTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task Increment_landing_between_snapshot_and_flag_reset_is_not_stranded()
    {
        var helperId = Guid.NewGuid();
        long applied = 0;
        int flushInvocations = 0;

        Task Flush(Guid id, long delta, CancellationToken ct)
        {
            Interlocked.Increment(ref flushInvocations);
            Interlocked.Add(ref applied, delta);
            return Task.CompletedTask;
        }

        await using var coalescer = new HelperCoalescer(Flush, NullLogger<HelperCoalescer>.Instance);

        await coalescer.EnqueueAsync(helperId, PrimedDelta, CancellationToken.None);

        int hookFired = 0;
        coalescer.FlushMidpointHookForTests = async () =>
        {
            if (Interlocked.Exchange(ref hookFired, 1) != 0)
                return;
            await coalescer.EnqueueAsync(helperId, StrandedDelta, CancellationToken.None);
        };

        await coalescer.FlushSlotForTestsAsync(helperId);

        _out.WriteLine(
            $"After driven flush: applied={Interlocked.Read(ref applied)} " +
            $"flushInvocations={Volatile.Read(ref flushInvocations)} hookFired={Volatile.Read(ref hookFired)}");

        Volatile.Read(ref hookFired).Should().Be(1, "the interleaving hook must have run exactly once");

        Interlocked.Read(ref applied).Should().Be(ExpectedTotal,
            "the increment enqueued between the snapshot and the flag reset must not be stranded " +
            "(buggy snapshot-before-reset order loses StrandedDelta = {0})", StrandedDelta);

        var (pending, scheduled) = coalescer.PeekSlotForTests(helperId);
        _out.WriteLine($"Slot after flush: pending={pending} scheduled={scheduled}");
        (pending == 0 || scheduled).Should().BeTrue(
            "a pending delta must always have a scheduled flush; the strand leaves pending>0 with IsFlushScheduled=0");
    }
}
