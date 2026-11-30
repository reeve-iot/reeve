using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Slots;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Slots;

public sealed class DeadlockRetryingClusterSlotsTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(20);

    private readonly IClusterSlots _inner = Substitute.For<IClusterSlots>();
    private readonly DeadlockRetryingClusterSlots _slots;

    public DeadlockRetryingClusterSlotsTests() => _slots = new(_inner, NullLogger<DeadlockRetryingClusterSlots>.Instance);

    private static PostgresException Failure(string sqlState) => new("failed", "ERROR", "ERROR", sqlState);

    private Task<SlotAcquireResult> AcquireAsync() => _slots.AcquireAsync("k", "id", 1, Ttl, CancellationToken.None);

    [Fact]
    public async Task A_deadlock_is_retried_and_the_grant_of_the_second_call_is_returned()
    {
        var grant = new SlotAcquireResult.Acquired(Guid.NewGuid());
        _inner.AcquireAsync("k", "id", 1, Ttl, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<SlotAcquireResult>(Failure("40P01")), _ => Task.FromResult<SlotAcquireResult>(grant));

        var answer = await AcquireAsync();

        answer.Should().Be(grant);
        await _inner.Received(2).AcquireAsync("k", "id", 1, Ttl, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_second_deadlock_surfaces_unchanged()
    {
        var second = Failure("40P01");
        _inner.AcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<SlotAcquireResult>(Failure("40P01")), _ => Task.FromException<SlotAcquireResult>(second));

        var thrown = await FluentActions.Awaiting(AcquireAsync).Should().ThrowAsync<PostgresException>();

        thrown.Which.Should().BeSameAs(second);
        await _inner.Received(2).AcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Another_database_error_is_not_retried()
    {
        _inner.AcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<SlotAcquireResult>(Failure("40001")));

        await FluentActions.Awaiting(AcquireAsync).Should().ThrowAsync<PostgresException>().Where(e => e.SqlState == "40001");

        await _inner.Received(1).AcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_answer_that_is_not_a_grant_is_returned_without_a_retry()
    {
        var full = new SlotAcquireResult.Full();
        _inner.AcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SlotAcquireResult>(full));

        (await AcquireAsync()).Should().BeSameAs(full);

        await _inner.Received(1).AcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Renew_and_release_go_to_the_inner_instance_unchanged()
    {
        var token = Guid.NewGuid();
        _inner.RenewAsync("k", "id", token, Ttl, Arg.Any<CancellationToken>()).Returns(SlotRenewResult.Ended);
        _inner.ReleaseAsync("k", "id", token, Arg.Any<CancellationToken>()).Returns(true);

        (await _slots.RenewAsync("k", "id", token, Ttl)).Should().Be(SlotRenewResult.Ended);
        (await _slots.ReleaseAsync("k", "id", token)).Should().BeTrue();
    }

    [Fact]
    public async Task The_holder_read_goes_to_the_inner_instance()
    {
        IReadOnlyList<SlotHolder> holders = [new SlotHolder { Id = "id", ReplicaId = "replica-b", Epoch = 3 }];
        _inner.ReadHoldersAsync("k", Arg.Any<CancellationToken>()).Returns(holders);

        (await _slots.ReadHoldersAsync("k")).Should().BeSameAs(holders);
    }
}
