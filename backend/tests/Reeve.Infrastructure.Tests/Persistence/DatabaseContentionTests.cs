using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class DatabaseContentionTests
{
    public static TheoryData<string, string> EveryShape()
    {
        var data = new TheoryData<string, string>();
        foreach (var shape in new[]
                 {
                     ContentionFailures.Ef10SaveChanges, ContentionFailures.Ef11SaveChanges,
                     ContentionFailures.Ef10Query, ContentionFailures.Ef11Query,
                 })
        {
            data.Add(shape, PostgresErrorCodes.SerializationFailure);
            data.Add(shape, PostgresErrorCodes.DeadlockDetected);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryShape))]
    public void A_serialization_failure_or_deadlock_is_recognised_whatever_wraps_it(string shape, string sqlState)
    {
        DatabaseContention.IsSerializationFailureOrDeadlock(ContentionFailures.Of(shape, sqlState)).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(EveryShape))]
    public void A_serialization_failure_or_deadlock_is_never_a_lost_optimistic_race(string shape, string sqlState)
    {
        DatabaseContention.IsLostOptimisticRace(ContentionFailures.Of(shape, sqlState)).Should().BeFalse();
    }

    [Fact]
    public void A_concurrency_token_mismatch_is_a_lost_race_and_not_contention()
    {
        var lostRace = new DbUpdateConcurrencyException("The database operation was expected to affect 1 row(s), but actually affected 0 row(s).");

        DatabaseContention.IsLostOptimisticRace(lostRace).Should().BeTrue();
        DatabaseContention.IsSerializationFailureOrDeadlock(lostRace).Should().BeFalse();
    }

    [Theory]
    [InlineData(PostgresErrorCodes.UniqueViolation)]
    [InlineData(PostgresErrorCodes.LockNotAvailable)]
    [InlineData(PostgresErrorCodes.QueryCanceled)]
    public void Other_database_errors_are_not_contention(string sqlState)
    {
        var failure = new DbUpdateException("save", new PostgresException("other", "ERROR", "ERROR", sqlState));

        DatabaseContention.IsSerializationFailureOrDeadlock(failure).Should().BeFalse();
        DatabaseContention.IsLostOptimisticRace(failure).Should().BeFalse();
    }

    [Fact]
    public void An_entity_guard_refusal_is_neither()
    {
        var refusal = new InvalidOperationException("Session is not pending.");

        DatabaseContention.IsSerializationFailureOrDeadlock(refusal).Should().BeFalse();
        DatabaseContention.IsLostOptimisticRace(refusal).Should().BeFalse();
        DatabaseContention.IsDatabaseFault(refusal).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(EveryShape))]
    public void Contention_is_a_database_fault_whatever_wraps_it(string shape, string sqlState)
    {
        DatabaseContention.IsDatabaseFault(ContentionFailures.Of(shape, sqlState)).Should().BeTrue();
    }

    [Theory]
    [InlineData(ContentionFailures.Ef10SaveChanges)]
    [InlineData(ContentionFailures.Ef11SaveChanges)]
    [InlineData(ContentionFailures.Ef10Query)]
    [InlineData(ContentionFailures.Ef11Query)]
    public void A_lost_connection_is_a_database_fault_and_not_contention(string shape)
    {
        var failure = ContentionFailures.ConnectionLost(shape);

        DatabaseContention.IsDatabaseFault(failure).Should().BeTrue();
        DatabaseContention.IsSerializationFailureOrDeadlock(failure).Should().BeFalse();
        DatabaseContention.IsLostOptimisticRace(failure).Should().BeFalse();
    }

    [Fact]
    public void A_concurrency_token_mismatch_carries_no_provider_exception()
    {
        DatabaseContention.IsDatabaseFault(new DbUpdateConcurrencyException("affected 0 row(s)")).Should().BeFalse();
        DatabaseContention.FindProviderException<NpgsqlException>(new DbUpdateConcurrencyException("affected 0 row(s)"))
            .Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(EveryShape))]
    public void The_provider_exception_is_found_whatever_wraps_it(string shape, string sqlState)
    {
        DatabaseContention.FindProviderException<PostgresException>(ContentionFailures.Of(shape, sqlState))!
            .SqlState.Should().Be(sqlState);
    }

    [Theory]
    [InlineData(ContentionFailures.Ef10SaveChanges)]
    [InlineData(ContentionFailures.Ef11SaveChanges)]
    [InlineData(ContentionFailures.Ef10Query)]
    [InlineData(ContentionFailures.Ef11Query)]
    public void A_lost_connection_is_found_as_npgsql_and_not_as_postgres(string shape)
    {
        var failure = ContentionFailures.ConnectionLost(shape);

        DatabaseContention.FindProviderException<NpgsqlException>(failure)!.InnerException.Should().BeOfType<TimeoutException>();
        DatabaseContention.FindProviderException<PostgresException>(failure).Should().BeNull();
    }
}
