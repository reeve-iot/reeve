using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class PluginThreadTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_gate_ends_although_a_callback_got_no_thread()
    {
        var gate = new CallbackGate(new NoThreads());

        FluentActions.Invoking(() => gate.Run(() => { })).Should().Throw<TaskSchedulerException>();

        await gate.CloseAsync().WaitAsync(HangGuard);
    }

    [Fact]
    public async Task The_end_of_a_call_is_told_although_it_got_no_thread()
    {
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        PluginThread.RunSurely(told.SetResult, new NoThreads());

        await told.Task.WaitAsync(HangGuard);
    }

    private sealed class NoThreads : TaskScheduler
    {
        protected override void QueueTask(Task task) => throw new OutOfMemoryException();

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }
}
