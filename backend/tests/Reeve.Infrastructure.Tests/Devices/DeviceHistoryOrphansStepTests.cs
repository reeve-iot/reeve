using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Maintenance;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceHistoryOrphansStepTests
{
    private readonly IDeviceHistoryStore store = Substitute.For<IDeviceHistoryStore>();

    private DeviceHistoryOrphansStep Step() => new(store, NullLogger<DeviceHistoryOrphansStep>.Instance);

    [Fact]
    public async Task A_run_that_deleted_history_asks_to_run_again_and_one_that_found_none_is_done()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        IReadOnlyList<Guid> none = [];
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns([a, b], none);
        store.DeleteHistoryAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(30L);

        (await Step().RunAsync(CancellationToken.None)).Should().BeOfType<StepOutcome.MoreToDo>();
        await store.Received(1).DeleteHistoryAsync(a, Arg.Any<CancellationToken>());
        await store.Received(1).DeleteHistoryAsync(b, Arg.Any<CancellationToken>());

        (await Step().RunAsync(CancellationToken.None)).Should().BeOfType<StepOutcome.Done>();
    }

    [Fact]
    public async Task An_orphan_whose_delete_fails_does_not_stop_the_others_and_the_run_fails_with_its_id()
    {
        var (first, failing, last) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns([first, failing, last]);
        store.DeleteHistoryAsync(failing, Arg.Any<CancellationToken>()).Returns<Task<long>>(_ => throw new TimeoutException("statement timeout"));

        var run = () => Step().RunAsync(CancellationToken.None);

        (await run.Should().ThrowAsync<AggregateException>()).Which.Message
            .Should().Contain(failing.ToString()).And.NotContain(first.ToString()).And.NotContain(last.ToString());
        await store.Received(1).DeleteHistoryAsync(last, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stop_during_a_delete_ends_the_run_instead_of_counting_as_a_failed_orphan()
    {
        using var stopping = new CancellationTokenSource();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns([a, b]);
        store.DeleteHistoryAsync(a, Arg.Any<CancellationToken>()).Returns<Task<long>>(call =>
        {
            stopping.Cancel();
            throw new OperationCanceledException((CancellationToken)call[1]);
        });

        var run = () => Step().RunAsync(stopping.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        await store.DidNotReceive().DeleteHistoryAsync(b, Arg.Any<CancellationToken>());
    }
}
