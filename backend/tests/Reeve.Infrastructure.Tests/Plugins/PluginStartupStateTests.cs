using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginStartupStateTests
{
    [Fact]
    public void An_overdue_start_is_no_longer_reported_once_its_start_has_completed()
    {
        var startup = new PluginStartupState();
        var start = new TaskCompletionSource();
        var instanceId = Guid.NewGuid();
        startup.AddOverdueStart(new OverdueStart(instanceId, "hang", TimeSpan.FromSeconds(30)), start.Task);

        startup.OverdueStarts().Should().ContainSingle().Which.InstanceId.Should().Be(instanceId);
        start.SetResult();

        startup.OverdueStarts().Should().BeEmpty();
    }

    [Fact]
    public void An_overdue_start_is_no_longer_reported_once_its_start_has_failed()
    {
        var startup = new PluginStartupState();
        var start = new TaskCompletionSource();
        startup.AddOverdueStart(new OverdueStart(Guid.NewGuid(), "hang", TimeSpan.FromSeconds(30)), start.Task);

        start.SetException(new InvalidOperationException("start failed late"));

        startup.OverdueStarts().Should().BeEmpty();
    }
}
