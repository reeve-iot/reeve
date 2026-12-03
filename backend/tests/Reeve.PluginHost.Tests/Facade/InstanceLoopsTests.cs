using AwesomeAssertions;
using Reeve.PluginHost.Facade;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class InstanceLoopsTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static readonly AsyncLocal<string?> Ambient = new();

    [Fact]
    public async Task A_loop_started_from_a_call_does_not_see_the_ambient_state_of_that_call()
    {
        Ambient.Value = "first caller";
        var seenAtStart = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenAfterAwait = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var loop = InstanceLoops.Run(async () =>
        {
            seenAtStart.SetResult(Ambient.Value);
            await proceed.Task;
            seenAfterAwait.SetResult(Ambient.Value);
        });
        proceed.SetResult();
        await loop.WaitAsync(Guard);

        (await seenAtStart.Task.WaitAsync(Guard)).Should().BeNull();
        (await seenAfterAwait.Task.WaitAsync(Guard)).Should().BeNull();
        Ambient.Value.Should().Be("first caller");
    }

    [Fact]
    public async Task Starting_a_loop_leaves_the_flow_of_the_caller_intact()
    {
        Ambient.Value = "caller";

        await InstanceLoops.Run(() => Task.CompletedTask).WaitAsync(Guard);
        await Task.Yield();

        ExecutionContext.IsFlowSuppressed().Should().BeFalse();
        Ambient.Value.Should().Be("caller");
    }
}
