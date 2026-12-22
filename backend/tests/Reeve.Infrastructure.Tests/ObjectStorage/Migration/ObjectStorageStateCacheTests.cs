using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class ObjectStorageStateCacheTests
{
    private static readonly ObjectStorageState OnFolder = new("fs", null, null);

    [Theory]
    [InlineData("pending", true)]
    [InlineData("copying", true)]
    [InlineData("done", false)]
    [InlineData("failed", false)]
    [InlineData("snapshotting", false)]
    [InlineData("resnapshotting", false)]
    [InlineData("verifying", false)]
    [InlineData("cutover", false)]
    [InlineData(null, false)]
    public void Only_a_pending_or_copying_switch_is_open(string? status, bool open) =>
        new ObjectStorageState("db", Guid.NewGuid(), status).SwitchOpen.Should().Be(open);

    [Fact]
    public async Task Concurrent_first_callers_share_one_load_and_see_its_state()
    {
        var loads = 0;
        var answer = new TaskCompletionSource<ObjectStorageState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new ObjectStorageStateCache(_ =>
        {
            Interlocked.Increment(ref loads);
            return answer.Task;
        });

        var callers = Enumerable.Range(0, 5).Select(_ => states.GetAsync(CancellationToken.None).AsTask()).ToList();
        callers.Should().OnlyContain(caller => !caller.IsCompleted);
        answer.SetResult(OnFolder);

        (await Task.WhenAll(callers)).Should().OnlyContain(state => state == OnFolder);
        (await states.GetAsync(CancellationToken.None)).Should().Be(OnFolder);
        loads.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_first_load_fails_its_caller_and_the_next_caller_loads_again()
    {
        var loads = 0;
        var states = new ObjectStorageStateCache(_ => ++loads == 1
            ? Task.FromException<ObjectStorageState>(new InvalidOperationException("the database is away"))
            : Task.FromResult(OnFolder));

        var first = () => states.GetAsync(CancellationToken.None).AsTask();

        await first.Should().ThrowAsync<InvalidOperationException>().WithMessage("the database is away");
        (await states.GetAsync(CancellationToken.None)).Should().Be(OnFolder);
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_end_the_load_of_the_others()
    {
        var answer = new TaskCompletionSource<ObjectStorageState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new ObjectStorageStateCache(ct => answer.Task.WaitAsync(ct));
        using var gaveUp = new CancellationTokenSource();
        var impatient = states.GetAsync(gaveUp.Token).AsTask();
        var patient = states.GetAsync(CancellationToken.None).AsTask();

        await gaveUp.CancelAsync();
        await ((Func<Task>)(() => impatient)).Should().ThrowAsync<OperationCanceledException>();
        answer.SetResult(OnFolder);

        (await patient).Should().Be(OnFolder);
    }

    [Fact]
    public void The_synchronous_read_loads_the_state_before_its_first_answer() =>
        new ObjectStorageStateCache(async _ =>
        {
            await Task.Yield();
            return OnFolder;
        }).Get().Should().Be(OnFolder);

    [Fact]
    public void The_synchronous_read_fails_when_the_state_cannot_be_loaded()
    {
        var states = new ObjectStorageStateCache(
            _ => Task.FromException<ObjectStorageState>(new InvalidOperationException("the database is away")));

        states.Invoking(cache => cache.Get()).Should().Throw<InvalidOperationException>().WithMessage("the database is away");
    }

    [Fact]
    public async Task A_failed_reload_keeps_the_state_that_was_known()
    {
        var loads = 0;
        var states = new ObjectStorageStateCache(_ => ++loads == 1
            ? Task.FromResult(OnFolder)
            : Task.FromException<ObjectStorageState>(new InvalidOperationException("the database is away")));
        await states.GetAsync(CancellationToken.None);

        var reload = () => states.ReloadAsync(CancellationToken.None);

        await reload.Should().ThrowAsync<InvalidOperationException>();
        states.Get().Should().Be(OnFolder);
    }
}
