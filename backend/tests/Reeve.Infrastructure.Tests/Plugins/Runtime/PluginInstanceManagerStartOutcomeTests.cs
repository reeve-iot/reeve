using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceManagerStartOutcomeTests : PluginInstanceManagerExitTestBase
{
    [Fact]
    public async Task A_start_cancelled_at_the_gate_is_a_cancellation_and_writes_nothing()
    {
        var manager = NewManager(new StubFactory());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, cancelled.Token);

        result.Should().Be(new CallResult.Cancelled());
        _records.Get(_instanceId).Should().BeNull();
        await manager.Invoking(m => m.StartInstanceAsync(_instanceId, cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }
}
