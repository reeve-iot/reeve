using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Devices;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Cluster;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceHistoryOrphanSweepPassTests
{
    private readonly IDeviceHistoryStore store = Substitute.For<IDeviceHistoryStore>();
    private readonly TestOwnedContext context = new(DeviceHistoryOrphanSweepJob.Key);
    private readonly DeviceHistoryOrphanSweepJob sweep;

    public DeviceHistoryOrphanSweepPassTests()
    {
        var services = new ServiceCollection().AddScoped(_ => store).BuildServiceProvider();
        var time = new FakeTimeProvider();
        sweep = new DeviceHistoryOrphanSweepJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            new DeviceHistorySweepSignal(time, new FakeClusterBus()),
            time,
            NullLogger<DeviceHistoryOrphanSweepJob>.Instance);
    }

    [Fact]
    public async Task Every_orphan_found_has_its_history_deleted_and_the_rows_are_counted()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns([a, b]);
        store.DeleteHistoryAsync(a, Arg.Any<CancellationToken>()).Returns(30L);
        store.DeleteHistoryAsync(b, Arg.Any<CancellationToken>()).Returns(12L);

        var deleted = await sweep.RunPassAsync(context, CancellationToken.None);

        deleted.Should().Be(42);
    }

    [Fact]
    public async Task An_orphan_whose_delete_fails_is_skipped_and_the_others_still_progress()
    {
        var (first, failing, last) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns([first, failing, last]);
        store.DeleteHistoryAsync(first, Arg.Any<CancellationToken>()).Returns(5L);
        store.DeleteHistoryAsync(failing, Arg.Any<CancellationToken>()).Returns<Task<long>>(_ => throw new TimeoutException("statement timeout"));
        store.DeleteHistoryAsync(last, Arg.Any<CancellationToken>()).Returns(7L);

        var deleted = await sweep.RunPassAsync(context, CancellationToken.None);

        deleted.Should().Be(12, "the orphans before and after the failing one were deleted");
        await store.Received(1).DeleteHistoryAsync(last, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pass_that_cannot_read_the_orphans_deletes_nothing_and_does_not_throw()
    {
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns<Task<IReadOnlyList<Guid>>>(_ => throw new InvalidOperationException("db down"));

        var deleted = await sweep.RunPassAsync(context, CancellationToken.None);

        deleted.Should().Be(0);
    }

    [Fact]
    public async Task A_stopping_tenure_ends_the_pass_between_orphans_instead_of_skipping_them_as_failures()
    {
        using var stopping = new CancellationTokenSource();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns([a, b]);
        store.DeleteHistoryAsync(a, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            stopping.Cancel();
            return Task.FromResult(3L);
        });

        var act = () => sweep.RunPassAsync(context, stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await store.DidNotReceive().DeleteHistoryAsync(b, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_lost_tenure_deletes_no_further_history_and_is_not_counted_as_a_failed_orphan()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        store.FindOrphansAsync(Arg.Any<CancellationToken>()).Returns([a, b]);
        store.DeleteHistoryAsync(a, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            context.Revoke();
            return Task.FromResult(3L);
        });

        var act = () => sweep.RunPassAsync(context, CancellationToken.None);

        await act.Should().ThrowAsync<OwnershipLostException>();
        await store.DidNotReceive().DeleteHistoryAsync(b, Arg.Any<CancellationToken>());
    }
}
