using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class SystemStatusWorkloadVolumesTests
{
    private static readonly Guid First = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Broken = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid Last = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");

    private readonly ISystemStatusWorkloadVolumeStatusReader _reader = Substitute.For<ISystemStatusWorkloadVolumeStatusReader>();
    private readonly FakeTimeProvider _time = new();
    private readonly SystemStatusWorkloadVolumes _volumes;

    public SystemStatusWorkloadVolumesTests()
    {
        var services = new ServiceCollection().AddScoped(_ => _reader).BuildServiceProvider();
        _volumes = new SystemStatusWorkloadVolumes(
            services.GetRequiredService<IServiceScopeFactory>(), _time, NullLogger<SystemStatusWorkloadVolumes>.Instance);
    }

    [Fact]
    public async Task A_workload_whose_read_throws_is_reported_on_its_own_row_and_the_others_are_still_read()
    {
        _reader.ReadVolumeStatusAsync(First, Arg.Any<CancellationToken>()).Returns(WorkloadVolumeStatusResult.Applicable([]));
        _reader.ReadVolumeStatusAsync(Broken, Arg.Any<CancellationToken>())
            .Returns<WorkloadVolumeStatusResult?>(_ => throw new InvalidOperationException("no image"));
        _reader.ReadVolumeStatusAsync(Last, Arg.Any<CancellationToken>()).Returns(WorkloadVolumeStatusResult.NotApplicable("docker"));

        var details = await ReadAsync(CancellationToken.None);

        details.Select(detail => (detail.WorkloadInstanceId, detail.Message)).Should().Equal(
            (First, null), (Broken, SystemStatusWorkloadVolumes.NotRead), (Last, "docker"));
    }

    [Fact]
    public async Task A_read_that_hangs_is_cut_off_at_the_deadline_and_the_rest_are_not_read()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reader.ReadVolumeStatusAsync(First, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return (WorkloadVolumeStatusResult?)null;
        });

        var reading = ReadAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _time.Advance(SystemStatusWorkloadVolumes.Budget);
        var details = await reading.WaitAsync(TimeSpan.FromSeconds(10));

        details.Select(detail => (detail.WorkloadInstanceId, detail.Message)).Should().Equal(
            (First, SystemStatusWorkloadVolumes.NotReadInTime),
            (Broken, SystemStatusWorkloadVolumes.NotReadInTime),
            (Last, SystemStatusWorkloadVolumes.NotReadInTime));
        await _reader.DidNotReceive().ReadVolumeStatusAsync(Last, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_turned_into_rows()
    {
        using var aborted = new CancellationTokenSource();
        _reader.ReadVolumeStatusAsync(First, Arg.Any<CancellationToken>()).Returns<WorkloadVolumeStatusResult?>(call =>
        {
            aborted.Cancel();
            throw new OperationCanceledException(call.Arg<CancellationToken>());
        });

        var read = () => ReadAsync(aborted.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_read_that_ignores_cancellation_does_not_hold_the_response_past_the_deadline()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkloadVolumeStatusResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _reader.ReadVolumeStatusAsync(First, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            entered.SetResult();
            return release.Task;
        });

        var reading = ReadAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _time.Advance(SystemStatusWorkloadVolumes.Budget);
        var details = await reading.WaitAsync(TimeSpan.FromSeconds(10));

        details.Select(detail => detail.Message).Should().AllBe(SystemStatusWorkloadVolumes.NotReadInTime);
        release.Task.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task No_read_starts_while_one_abandoned_at_an_earlier_deadline_has_not_returned()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkloadVolumeStatusResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        _reader.ReadVolumeStatusAsync(First, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref reads) > 1)
                return Task.FromResult<WorkloadVolumeStatusResult?>(WorkloadVolumeStatusResult.Applicable([]));
            entered.SetResult();
            return release.Task;
        });
        var stuck = ReadAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _time.Advance(SystemStatusWorkloadVolumes.Budget);
        await stuck.WaitAsync(TimeSpan.FromSeconds(10));

        var whileStuck = await ReadAsync(CancellationToken.None);
        var readsWhileStuck = reads;
        release.SetResult(null);
        await _volumes.AbandonedReadForTest.WaitAsync(TimeSpan.FromSeconds(10));
        var released = await ReadAsync(CancellationToken.None);

        whileStuck.Select(detail => detail.Message).Should().AllBe(SystemStatusWorkloadVolumes.NotReadInTime);
        readsWhileStuck.Should().Be(1);
        reads.Should().Be(2);
        released.Single(detail => detail.WorkloadInstanceId == First).Message.Should().BeNull();
    }

    [Fact]
    public async Task A_request_that_finds_a_read_running_reports_not_read_in_time_and_starts_none()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkloadVolumeStatusResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        _reader.ReadVolumeStatusAsync(First, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref reads);
            entered.TrySetResult();
            return release.Task;
        });
        var running = ReadAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var concurrent = await ReadAsync(CancellationToken.None);
        release.SetResult(WorkloadVolumeStatusResult.Applicable([]));
        var first = await running.WaitAsync(TimeSpan.FromSeconds(10));

        concurrent.Select(detail => detail.Message).Should().AllBe(SystemStatusWorkloadVolumes.NotReadInTime);
        reads.Should().Be(1);
        first.Single(detail => detail.WorkloadInstanceId == First).Message.Should().BeNull();
    }

    private Task<IReadOnlyList<Reeve.Contracts.SystemWorkloadVolumeDetail>> ReadAsync(CancellationToken cancellationToken) =>
        _volumes.ReadAsync([First, Broken, Last], cancellationToken);
}
