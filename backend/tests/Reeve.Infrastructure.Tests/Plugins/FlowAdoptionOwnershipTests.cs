using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class FlowAdoptionOwnershipTests
{
    private static readonly RedisKey Key = "flow:1";
    private static readonly ReplicaProcess Mine = new("a", Guid.NewGuid());
    private static readonly ReplicaProcess Other = new("b", Guid.NewGuid());
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private readonly IDatabase _db = Substitute.For<IDatabase>();
    private readonly ITransaction _transaction = Substitute.For<ITransaction>();

    public FlowAdoptionOwnershipTests()
    {
        _db.CreateTransaction(Arg.Any<object?>()).Returns(_transaction);
        _transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(true);
        _transaction.StringSetAsync(default, default, default, default, default, default).ReturnsForAnyArgs(true);
    }

    private static string? Read(string raw) => raw == "unreadable" ? null : raw;

    private static ReplicaProcess? OwnerOf(string state) => state switch
    {
        "mine" => Mine,
        "other" => Other,
        _ => null,
    };

    private static string WithOwner(string state, ReplicaProcess? owner) => $"{state}@{owner?.ReplicaId}";

    private void Stores(RedisValue value) =>
        _db.StringGetAsync(Key, Arg.Any<CommandFlags>()).Returns(value);

    [Fact]
    public async Task A_write_by_the_owner_replaces_the_stored_flow()
    {
        Stores("mine");

        var result = await FlowAdoption.UpdateAsOwnerAsync(_db, Key, "mine", Ttl, Read, OwnerOf, WithOwner, Mine);

        result.Outcome.Should().Be(FlowWrite.Written);
    }

    [Theory]
    [InlineData("other", true)]
    [InlineData("ownerless", false)]
    [InlineData("unreadable", false)]
    public async Task A_write_by_a_replica_that_does_not_own_the_flow_is_refused_and_stores_nothing(string stored, bool reportsOwner)
    {
        Stores(stored);

        var result = await FlowAdoption.UpdateAsOwnerAsync(_db, Key, "mine", Ttl, Read, OwnerOf, WithOwner, Mine);

        result.Outcome.Should().Be(FlowWrite.NotOwner);
        (result.Stored is not null).Should().Be(reportsOwner);
        await _transaction.DidNotReceiveWithAnyArgs().ExecuteAsync(default);
    }

    [Fact]
    public async Task A_write_to_a_flow_that_expired_reports_it_gone()
    {
        Stores(RedisValue.Null);

        var result = await FlowAdoption.UpdateAsOwnerAsync(_db, Key, "mine", Ttl, Read, OwnerOf, WithOwner, Mine);

        result.Outcome.Should().Be(FlowWrite.Gone);
    }
}
