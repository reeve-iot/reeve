using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class ForwardedAlertDeliveryTests
{
    private readonly FakeAlertSubscriberSlots slots = new();

    private static PoolTypeForwardRequest Request(string name, string code, JsonElement? body = null) =>
        new(
            Reeve.PluginHost.Protocol.PoolBuild.Current, "garage", Guid.NewGuid(), ScopeRig.TypeId, PoolTypeForwardOperations.AlertDeliver,
            body ?? PoolTypeForwardWire.WriteAlertRequest(new PoolTypeAlertRequest(
                name, JsonSerializer.SerializeToElement(new AlertDeliveryRequest(PooledAlertRig.Alert(code)), PoolPluginJson.Default.AlertDeliveryRequest))),
            30_000);

    [Theory]
    [InlineData(nameof(AlertEnqueueResult.Queued), PoolTypeAlertOutcomes.Queued)]
    [InlineData(nameof(AlertEnqueueResult.Full), PoolTypeAlertOutcomes.Full)]
    [InlineData(nameof(AlertEnqueueResult.NoSlot), PoolTypeAlertOutcomes.NoSlot)]
    public async Task The_alert_is_enqueued_by_the_plugin_type_and_the_subscriber_name_and_the_outcome_is_the_answer(string result, string outcome)
    {
        slots.Enqueued = Enum.Parse<AlertEnqueueResult>(result);

        var answer = await new ForwardedAlertDelivery(() => slots).RunAsync(Request("Fixture.Alerts.FixtureSubscriber", "front-door"), CancellationToken.None);

        PoolTypeForwardWire.ReadAlertAnswer(answer).Outcome.Should().Be(outcome);
        var queued = slots.Queued.Should().ContainSingle().Which;
        (queued.PluginTypeId, queued.SubscriberName, queued.Alert.Code).Should().Be((ScopeRig.TypeId, "Fixture.Alerts.FixtureSubscriber", "front-door"));
    }

    [Fact]
    public async Task A_body_that_is_not_an_alert_delivery_is_refused_and_enqueues_nothing()
    {
        var body = JsonSerializer.SerializeToElement(new { nope = 1 });

        var failure = await new ForwardedAlertDelivery(() => slots).Awaiting(op => op.RunAsync(Request("x", "y", body), CancellationToken.None))
            .Should().ThrowAsync<JsonException>();

        failure.Which.Should().NotBeNull();
        slots.Queued.Should().BeEmpty();
    }
}
