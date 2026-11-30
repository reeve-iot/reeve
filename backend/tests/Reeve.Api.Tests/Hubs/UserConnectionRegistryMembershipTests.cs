using AwesomeAssertions;
using Reeve.Api.Hubs;
using Xunit;

namespace Reeve.Api.Tests.Hubs;

public sealed class UserConnectionRegistryMembershipTests
{
    private static UserConnectionRegistry CreateRegistry() => new();

    [Fact]
    public void GetConnections_Empty_ReturnsEmptySet()
    {
        var registry = CreateRegistry();

        var result = registry.GetConnections(Guid.NewGuid());

        result.Should().BeEmpty();
    }

    [Fact]
    public void Add_RegistersConnection()
    {
        var registry = CreateRegistry();
        var userId = Guid.NewGuid();

        registry.Add(userId, "conn-1");

        registry.GetConnections(userId).Should().Contain("conn-1");
        registry.UserCount.Should().Be(1);
    }

    [Fact]
    public void Add_MultipleConnectionsForSameUser_AllPresent()
    {
        var registry = CreateRegistry();
        var userId = Guid.NewGuid();

        registry.Add(userId, "conn-1");
        registry.Add(userId, "conn-2");
        registry.Add(userId, "conn-3");

        registry.GetConnections(userId).Should().BeEquivalentTo(new[] { "conn-1", "conn-2", "conn-3" });
        registry.UserCount.Should().Be(1);
    }

    [Fact]
    public void Add_IsIdempotent()
    {
        var registry = CreateRegistry();
        var userId = Guid.NewGuid();

        registry.Add(userId, "conn-1");
        registry.Add(userId, "conn-1");

        registry.GetConnections(userId).Should().BeEquivalentTo(new[] { "conn-1" });
    }

    [Fact]
    public void Remove_OneOfMany_LeavesOthers()
    {
        var registry = CreateRegistry();
        var userId = Guid.NewGuid();
        registry.Add(userId, "conn-1");
        registry.Add(userId, "conn-2");
        registry.Add(userId, "conn-3");

        registry.Remove(userId, "conn-2");

        registry.GetConnections(userId).Should().BeEquivalentTo(new[] { "conn-1", "conn-3" });
    }

    [Fact]
    public void Remove_LastConnection_DropsUserEntry()
    {
        var registry = CreateRegistry();
        var userId = Guid.NewGuid();
        registry.Add(userId, "conn-1");
        registry.UserCount.Should().Be(1);

        registry.Remove(userId, "conn-1");

        registry.UserCount.Should().Be(0);
        registry.GetConnections(userId).Should().BeEmpty();
    }

    [Fact]
    public void Remove_UnknownUser_NoOp()
    {
        var registry = CreateRegistry();
        var userId = Guid.NewGuid();

        var act = () => registry.Remove(userId, "nope");

        act.Should().NotThrow();
        registry.UserCount.Should().Be(0);
    }

    [Fact]
    public async Task ConcurrentAddRemove_DoesNotLoseEntries()
    {
        var registry = CreateRegistry();
        var userId = Guid.NewGuid();
        var addTasks = Enumerable.Range(0, 50)
            .Select(i => Task.Run(() => registry.Add(userId, $"conn-{i}")))
            .ToArray();

        await Task.WhenAll(addTasks);
        var afterAdd = registry.GetConnections(userId);
        afterAdd.Count.Should().Be(50);

        var removeTasks = Enumerable.Range(0, 25)
            .Select(i => Task.Run(() => registry.Remove(userId, $"conn-{i}")))
            .ToArray();

        await Task.WhenAll(removeTasks);
        var afterRemove = registry.GetConnections(userId);
        afterRemove.Count.Should().Be(25);
        for (int i = 25; i < 50; i++)
        {
            afterRemove.Should().Contain($"conn-{i}");
        }
    }

    [Fact]
    public async Task ConnectDisconnect_NoMemoryLeak()
    {
        var registry = CreateRegistry();

        var cycles = Enumerable.Range(0, 500).Select(i => Task.Run(() =>
        {
            var userId = Guid.NewGuid();
            registry.Add(userId, $"conn-{i}-a");
            registry.Add(userId, $"conn-{i}-b");
            registry.Remove(userId, $"conn-{i}-a");
            registry.Remove(userId, $"conn-{i}-b");
        }));

        await Task.WhenAll(cycles);

        registry.UserCount.Should().Be(0);
    }
}
