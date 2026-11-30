using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceManagerReloadStopExitsTests : PluginInstanceManagerExitTestBase
{
    [Fact]
    public async Task Stopping_an_instance_this_replica_never_ran_writes_no_record()
    {
        var manager = NewManager(new StubFactory());

        var result = await manager.StopInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Stopped());
        _records.Get(_instanceId).Should().BeNull();
    }

    [Fact]
    public async Task Reloading_an_instance_that_is_not_running_answers_gone()
    {
        var manager = NewManager(new StubFactory());

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Gone());
        await manager.Invoking(m => m.ReloadPluginInstanceAsync(_instanceId, default))
            .Should().ThrowAsync<PluginInstanceNotRunningException>();
    }
}
