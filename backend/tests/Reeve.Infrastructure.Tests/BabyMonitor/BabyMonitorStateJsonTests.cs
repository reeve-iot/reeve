using System.Text.Json.Nodes;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Infrastructure.BabyMonitor;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.BabyMonitor;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorStateJsonTests
{
    [Fact]
    public void A_state_round_trips_and_unknown_schema_is_ignored()
    {
        var rules = new BabyMonitorRules(Guid.NewGuid(), 2, Guid.NewGuid(), new HashSet<string>(), 0,
            TimeSpan.Zero, 0, false, TimeSpan.Zero, TimeSpan.FromMinutes(2), null);
        var episode = new BabyMonitorEpisode(Guid.NewGuid(), DateTimeOffset.UtcNow, BabyMonitorTrigger.Motion, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, null, null);
        var machine = BabyMonitorMachineState.Initial(rules) with { Episode = episode };
        var recent = new BabyMonitorRecentEvent(DateTimeOffset.UtcNow, "episode-started", "motion", null, null, null);
        var state = new BabyMonitorStoredState(BabyMonitorStoredState.CurrentSchemaVersion,
            machine, BabyMonitorStoredState.StreamOrigin, [recent], Guid.NewGuid());

        var serialized = BabyMonitorStateJson.Serialize(state);
        var restored = BabyMonitorStateJson.TryDeserialize(serialized);

        restored.Should().BeEquivalentTo(state);
    }

    [Fact]
    public void A_raised_health_round_trips()
    {
        var state = CreateState() with { Health = RaisedHealth() };

        var restored = BabyMonitorStateJson.TryDeserialize(BabyMonitorStateJson.Serialize(state));

        restored.Should().NotBeNull();
        restored!.Health.Should().BeEquivalentTo(state.Health);
        restored.Health!.Reasons().Should().ContainSingle();
    }

    [Fact]
    public void A_state_written_before_health_existed_reads_with_no_health()
    {
        var state = CreateState();
        var node = JsonNode.Parse(BabyMonitorStateJson.Serialize(state))!.AsObject();
        node.Remove("health").Should().BeTrue();

        var restored = BabyMonitorStateJson.TryDeserialize(node.ToJsonString());

        restored.Should().NotBeNull();
        restored!.Health.Should().BeNull();
        restored.Machine.Episode.Should().Be(state.Machine.Episode);
    }

    [Fact]
    public void A_health_with_a_null_picture_is_dropped_and_the_rest_of_the_state_survives()
    {
        var state = CreateState() with { Health = RaisedHealth() };
        var node = JsonNode.Parse(BabyMonitorStateJson.Serialize(state))!;
        node["health"]!["picture"] = null;

        var restored = BabyMonitorStateJson.TryDeserialize(node.ToJsonString());

        restored.Should().NotBeNull();
        restored!.Health.Should().BeNull();
        restored.Machine.Episode.Should().Be(state.Machine.Episode);
        restored.Cursor.Should().Be(state.Cursor);
    }

    [Fact]
    public void Null_health_signal_is_dropped_without_losing_episode_cursor_or_recent_events()
    {
        var state = CreateState();
        var node = JsonNode.Parse(BabyMonitorStateJson.Serialize(state))!;
        node["health"] = new JsonObject { ["cameraDeviceId"] = null, ["availability"] = null, ["picture"] = new JsonObject() };
        var restored = BabyMonitorStateJson.TryDeserialize(node.ToJsonString());
        restored.Should().NotBeNull();
        restored!.Health.Should().BeNull();
        restored.Machine.Episode.Should().Be(state.Machine.Episode);
        restored.Cursor.Should().Be(state.Cursor);
        restored.Recent.Should().BeEquivalentTo(state.Recent);
    }

    private static BabyMonitorHealthState RaisedHealth() => BabyMonitorHealthState.Initial(Guid.NewGuid()) with
    {
        Availability = new BabyMonitorSignalState(true, DateTimeOffset.UtcNow.AddMinutes(-2), null, DateTimeOffset.UtcNow)
    };

    private static BabyMonitorStoredState CreateState()
    {
        var rules = new BabyMonitorRules(Guid.NewGuid(), 2, Guid.NewGuid(), new HashSet<string>(), 0,
            TimeSpan.Zero, 0, false, TimeSpan.Zero, TimeSpan.FromMinutes(2), null);
        var episode = new BabyMonitorEpisode(Guid.NewGuid(), DateTimeOffset.UtcNow, BabyMonitorTrigger.Motion, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, null, null);
        var recent = new BabyMonitorRecentEvent(DateTimeOffset.UtcNow, "episode-started", "motion", null, null, null);
        return new BabyMonitorStoredState(1, BabyMonitorMachineState.Initial(rules) with { Episode = episode }, "123-0", [recent], Guid.NewGuid());
    }

    [Fact]
    public void Parser_rejects_recent_null_items()
    {
        var rules = new BabyMonitorRules(Guid.NewGuid(), 2, Guid.NewGuid(), new HashSet<string>(), 0,
            TimeSpan.Zero, 0, false, TimeSpan.Zero, TimeSpan.FromMinutes(2), null);
        var episode = new BabyMonitorEpisode(Guid.NewGuid(), DateTimeOffset.UtcNow, BabyMonitorTrigger.Motion, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, null, null);
        var machine = BabyMonitorMachineState.Initial(rules) with { Episode = episode };
        var recent = new BabyMonitorRecentEvent(DateTimeOffset.UtcNow, "episode-started", "motion", null, null, null);
        var state = new BabyMonitorStoredState(BabyMonitorStoredState.CurrentSchemaVersion,
            machine, BabyMonitorStoredState.StreamOrigin, [recent], Guid.NewGuid());

        var serialized = BabyMonitorStateJson.Serialize(state);
        var corruptNode = JsonNode.Parse(serialized)!;
        corruptNode["recent"]![0] = null;

        BabyMonitorStateJson.TryDeserialize(corruptNode.ToJsonString()).Should().BeNull();
    }

    [Fact]
    public void Parser_rejects_null_recent_detections()
    {
        var rules = new BabyMonitorRules(Guid.NewGuid(), 2, Guid.NewGuid(), new HashSet<string>(), 0,
            TimeSpan.Zero, 0, false, TimeSpan.Zero, TimeSpan.FromMinutes(2), null);
        var episode = new BabyMonitorEpisode(Guid.NewGuid(), DateTimeOffset.UtcNow, BabyMonitorTrigger.Motion, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, null, null);
        var machine = BabyMonitorMachineState.Initial(rules) with { Episode = episode };
        var recent = new BabyMonitorRecentEvent(DateTimeOffset.UtcNow, "episode-started", "motion", null, null, null);
        var state = new BabyMonitorStoredState(BabyMonitorStoredState.CurrentSchemaVersion,
            machine, BabyMonitorStoredState.StreamOrigin, [recent], Guid.NewGuid());

        var serialized = BabyMonitorStateJson.Serialize(state);
        var corruptNode = JsonNode.Parse(serialized)!;
        corruptNode["machine"]!["recentDetections"] = null;

        BabyMonitorStateJson.TryDeserialize(corruptNode.ToJsonString()).Should().BeNull();
    }

    [Fact]
    public void Parser_rejects_invalid_trigger()
    {
        var rules = new BabyMonitorRules(Guid.NewGuid(), 2, Guid.NewGuid(), new HashSet<string>(), 0,
            TimeSpan.Zero, 0, false, TimeSpan.Zero, TimeSpan.FromMinutes(2), null);
        var episode = new BabyMonitorEpisode(Guid.NewGuid(), DateTimeOffset.UtcNow, BabyMonitorTrigger.Motion, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, null, null);
        var machine = BabyMonitorMachineState.Initial(rules) with { Episode = episode };
        var recent = new BabyMonitorRecentEvent(DateTimeOffset.UtcNow, "episode-started", "motion", null, null, null);
        var state = new BabyMonitorStoredState(BabyMonitorStoredState.CurrentSchemaVersion,
            machine, BabyMonitorStoredState.StreamOrigin, [recent], Guid.NewGuid());

        var serialized = BabyMonitorStateJson.Serialize(state);
        var corruptNode = JsonNode.Parse(serialized)!;
        corruptNode["machine"]!["episode"]!["trigger"] = 5;

        BabyMonitorStateJson.TryDeserialize(corruptNode.ToJsonString()).Should().BeNull();
    }

    [Fact]
    public void Parser_rejects_unknown_schema_and_missing_required_fields()
    {
        BabyMonitorStateJson.TryDeserialize("{\"schemaVersion\":99}").Should().BeNull();
        BabyMonitorStateJson.TryDeserialize("{\"schemaVersion\":1}").Should().BeNull();
        BabyMonitorStateJson.TryDeserialize("{\"schemaVersion\":1,\"machine\":null}").Should().BeNull();
        BabyMonitorStateJson.TryDeserialize("invalid json").Should().BeNull();
    }

    [Fact]
    public async Task Session_index_contention_stops_after_five_attempts()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        var transaction = Substitute.For<ITransaction>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);
        db.HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns([]);
        db.CreateTransaction(Arg.Any<object>()).Returns(transaction);
        transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(Task.FromResult(false));
        var store = new RedisBabyMonitorSessionStore(redis,
            Options.Create(new BabyMonitorOptions { SessionTtlSeconds = 90, MaxSessionsPerProfile = 16 }));

        var act = () => store.CreateAsync(Guid.NewGuid(), Guid.NewGuid(), "phone", default);

        await act.Should().ThrowAsync<BabyMonitorUnavailableException>();
        await transaction.Received(5).ExecuteAsync(Arg.Any<CommandFlags>());
        await db.Received(5).HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>());
    }
}
