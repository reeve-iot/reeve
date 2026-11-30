using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Storage;
using NSubstitute;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class ObjectStorageLeaseTests
{
    [Fact]
    public async Task A_read_lease_completes_with_a_cancelled_token_without_committing()
    {
        var transaction = RefusingCommitOnCancelledToken();
        await using var lease = new ObjectStorageLease(
            Substitute.For<IObjectStorageBackend>(), transaction, ownedContext: null, mutating: false);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => lease.CompleteAsync(cancelled.Token);

        await act.Should().NotThrowAsync();
        await transaction.DidNotReceiveWithAnyArgs().CommitAsync(default);
    }

    [Fact]
    public async Task A_read_lease_releases_its_transaction_on_dispose()
    {
        var transaction = RefusingCommitOnCancelledToken();
        var lease = new ObjectStorageLease(
            Substitute.For<IObjectStorageBackend>(), transaction, ownedContext: null, mutating: false);
        await lease.CompleteAsync(CancellationToken.None);

        await lease.DisposeAsync();

        await transaction.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_writing_lease_commits_its_transaction()
    {
        var transaction = RefusingCommitOnCancelledToken();
        await using var lease = new ObjectStorageLease(
            Substitute.For<IObjectStorageBackend>(), transaction, ownedContext: null, mutating: true);

        await lease.CompleteAsync(CancellationToken.None);

        await transaction.Received(1).CommitAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_writing_lease_refuses_to_complete_with_a_cancelled_token_so_the_write_rolls_back()
    {
        var transaction = RefusingCommitOnCancelledToken();
        await using var lease = new ObjectStorageLease(
            Substitute.For<IObjectStorageBackend>(), transaction, ownedContext: null, mutating: true);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => lease.CompleteAsync(cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static IDbContextTransaction RefusingCommitOnCancelledToken()
    {
        var transaction = Substitute.For<IDbContextTransaction>();
        transaction.CommitAsync(Arg.Any<CancellationToken>()).Returns(call =>
            call.Arg<CancellationToken>().IsCancellationRequested
                ? Task.FromCanceled(call.Arg<CancellationToken>())
                : Task.CompletedTask);
        return transaction;
    }
}
