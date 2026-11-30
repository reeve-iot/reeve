using AwesomeAssertions;
using Reeve.Infrastructure.Devices.MissingReferences;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.MissingReferences;

public sealed class CleanRunMemoTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid Automation = Guid.NewGuid();

    [Fact]
    public void A_clean_check_is_reused_until_a_device_is_removed()
    {
        var memo = new CleanRunMemo();
        memo.Record(Automation, removalEpoch: 3, Now, stopped: false);

        memo.IsClean(Automation, 3, Now.AddSeconds(10)).Should().BeTrue();
        memo.IsClean(Automation, 4, Now.AddSeconds(10)).Should().BeFalse();
    }

    [Fact]
    public void A_clean_check_expires_so_a_removal_on_another_replica_is_seen()
    {
        var memo = new CleanRunMemo();
        memo.Record(Automation, 3, Now, stopped: false);

        memo.IsClean(Automation, 3, Now + CleanRunMemo.CleanFor).Should().BeFalse();
    }

    [Fact]
    public void A_stopped_automation_is_checked_again_on_every_run()
    {
        var memo = new CleanRunMemo();
        memo.Record(Automation, 3, Now, stopped: false);
        memo.Record(Automation, 3, Now.AddSeconds(1), stopped: true);

        memo.IsClean(Automation, 3, Now.AddSeconds(2)).Should().BeFalse();
    }
}
