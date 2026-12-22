using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallEventTests
{
    private static readonly Guid Intent = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void Round_trips_through_json_preserving_every_field()
    {
        var evt = new PluginInstallEvent(
            RepositoryId: "11111111-1111-1111-1111-111111111111",
            PluginTypeId: "com.example.sink",
            Version: "1.4.0",
            OriginReplicaId: "replica-A");

        var json = JsonSerializer.Serialize(evt);
        var back = JsonSerializer.Deserialize<PluginInstallEvent>(json);

        back.Should().Be(evt);
    }

    [Fact]
    public void An_event_from_an_earlier_peer_without_a_target_reads_as_a_broadcast()
    {
        const string fromAnEarlierPeer =
            """{"repositoryId":"repo","pluginTypeId":"com.example.sink","version":"1.4.0","kind":"NotificationSink","originReplicaId":"replica-A"}""";

        var read = JsonSerializer.Deserialize<PluginInstallEvent>(fromAnEarlierPeer, ClusterBus.JsonOptions)!;

        read.Should().Be(new PluginInstallEvent("repo", "com.example.sink", "1.4.0", "replica-A"));
        read.TargetReplicaId.Should().BeNull();
        read.IntentId.Should().BeNull();

    }

    [Fact]
    public void A_targeted_event_round_trips_under_targetReplicaId_and_intentId()
    {
        var sent = new PluginInstallEvent(
            "repo", "com.example.sink", "1.4.0", "replica-A",
            TargetReplicaId: "replica-B", IntentId: Intent);

        var json = JsonSerializer.Serialize(sent, ClusterBus.JsonOptions);

        using (var document = JsonDocument.Parse(json))
        {
            document.RootElement.GetProperty("targetReplicaId").GetString().Should().Be("replica-B");
            document.RootElement.GetProperty("intentId").GetGuid().Should().Be(Intent);
        }

        JsonSerializer.Deserialize<PluginInstallEvent>(json, ClusterBus.JsonOptions).Should().Be(sent);
    }
}
