using AwesomeAssertions;
using Reeve.Api.Hubs;

namespace Reeve.Api.Tests.Hubs;

public class UserConnectionRegistryTests
{
    [Fact]
    public void GetConnections_returns_empty_for_unknown_user()
    {
        var registry = new UserConnectionRegistry();

        registry.GetConnections(Guid.NewGuid()).Should().BeEmpty();
    }

    [Fact]
    public void Add_then_Get_returns_the_connection()
    {
        var registry = new UserConnectionRegistry();
        var userId = Guid.NewGuid();

        registry.Add(userId, "c1");

        registry.GetConnections(userId).Should().BeEquivalentTo(new[] { "c1" });
    }

    [Fact]
    public void Add_is_idempotent_per_connection()
    {
        var registry = new UserConnectionRegistry();
        var userId = Guid.NewGuid();

        registry.Add(userId, "c1");
        registry.Add(userId, "c1");

        registry.GetConnections(userId).Should().BeEquivalentTo(new[] { "c1" });
    }

    [Fact]
    public void Remove_drops_the_user_entry_when_last_connection_goes_away()
    {
        var registry = new UserConnectionRegistry();
        var userId = Guid.NewGuid();
        registry.Add(userId, "c1");

        registry.Remove(userId, "c1");

        registry.UserCount.Should().Be(0);
        registry.GetConnections(userId).Should().BeEmpty();
    }

    [Fact]
    public void Remove_only_drops_the_listed_connection()
    {
        var registry = new UserConnectionRegistry();
        var userId = Guid.NewGuid();
        registry.Add(userId, "c1");
        registry.Add(userId, "c2");

        registry.Remove(userId, "c1");

        registry.GetConnections(userId).Should().BeEquivalentTo(new[] { "c2" });
    }

    [Fact]
    public void Remove_on_unknown_user_is_safe()
    {
        var registry = new UserConnectionRegistry();

        var act = () => registry.Remove(Guid.NewGuid(), "c1");

        act.Should().NotThrow();
    }

    [Fact]
    public async Task Concurrent_add_and_remove_leaves_consistent_state()
    {
        var registry = new UserConnectionRegistry();
        var userId = Guid.NewGuid();
        var connectionIds = Enumerable.Range(0, 200).Select(i => $"c{i}").ToArray();

        var addTasks = connectionIds.Select(id => Task.Run(() => registry.Add(userId, id)));
        var removeTasks = connectionIds.Take(100).Select(id => Task.Run(() => registry.Remove(userId, id)));
        await Task.WhenAll(addTasks.Concat(removeTasks));

        foreach (var id in connectionIds.Take(100))
        {
            registry.Remove(userId, id);
        }

        registry.GetConnections(userId).Should().BeEquivalentTo(connectionIds.Skip(100));
    }

    [Fact]
    public void Add_with_null_connectionId_throws()
    {
        var registry = new UserConnectionRegistry();

        var act = () => registry.Add(Guid.NewGuid(), null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Thousand_add_remove_cycles_leak_nothing()
    {
        var registry = new UserConnectionRegistry();

        for (var i = 0; i < 1000; i++)
        {
            var userId = Guid.NewGuid();
            var connectionId = $"conn-{i}";
            registry.Add(userId, connectionId);
            registry.Remove(userId, connectionId);
        }

        registry.UserCount.Should().Be(0);
    }
}
