using AwesomeAssertions;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerContextPayloadTests
{
    [Fact]
    public async Task The_three_argument_fire_forwards_the_key_and_the_payload()
    {
        string? capturedKey = "unset";
        IReadOnlyDictionary<string, object?>? capturedPayload = null;

        var context = new TriggerContext(Guid.NewGuid(), (key, payload, _) =>
        {
            capturedKey = key;
            capturedPayload = payload;
            return Task.CompletedTask;
        });

        await context.FireAsync(
            "event:cam|obs:1",
            new Dictionary<string, object?> { ["zone"] = "driveway", ["confidence"] = 0.87 },
            CancellationToken.None);

        capturedKey.Should().Be("event:cam|obs:1");
        capturedPayload.Should().NotBeNull();
        capturedPayload!["zone"].Should().Be("driveway");
        capturedPayload["confidence"].Should().Be(0.87);
    }

    [Fact]
    public async Task A_trigger_that_supplies_no_payload_behaves_exactly_as_today()
    {
        string? capturedKey = "unset";
        IReadOnlyDictionary<string, object?>? capturedPayload = new Dictionary<string, object?>();

        var context = new TriggerContext(Guid.NewGuid(), (key, payload, _) =>
        {
            capturedKey = key;
            capturedPayload = payload;
            return Task.CompletedTask;
        });

        await context.FireAsync("state:dev|obs:X", null, CancellationToken.None);

        capturedKey.Should().Be("state:dev|obs:X");
        capturedPayload.Should().BeNull("no payload is null, not an empty dictionary — Cron and Sun say nothing");
    }

    [Fact]
    public async Task A_fire_without_a_key_degrades_open()
    {
        string? capturedKey = "unset";
        IReadOnlyDictionary<string, object?>? capturedPayload = new Dictionary<string, object?>();

        var context = new TriggerContext(Guid.NewGuid(), (key, payload, _) =>
        {
            capturedKey = key;
            capturedPayload = payload;
            return Task.CompletedTask;
        });

        await context.FireAsync(null, null, CancellationToken.None);

        capturedKey.Should().BeNull("a null key degrades open (no dedup)");
        capturedPayload.Should().BeNull();
    }

    [Fact]
    public async Task A_payload_fire_forwards_the_key()
    {
        string? capturedKey = "unset";
        var context = new TriggerContext(Guid.NewGuid(), (key, _, _) =>
        {
            capturedKey = key;
            return Task.CompletedTask;
        });

        await context.FireAsync("k", new Dictionary<string, object?> { ["zone"] = "driveway" }, CancellationToken.None);

        capturedKey.Should().Be("k");
    }
}
