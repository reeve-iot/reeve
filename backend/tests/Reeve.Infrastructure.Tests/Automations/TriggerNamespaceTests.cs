using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Core.Expressions;
using Reeve.Infrastructure.Automations;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerNamespaceTests
{
    private static readonly DateTimeOffset FiredAt = new(2026, 8, 24, 23, 14, 5, TimeSpan.Zero);

    private static async Task<Trigger> ProjectAsync(Guid? triggerId, TriggerEnvelope? envelope) =>
        new(await ReeveExpressionNamespaces.Trigger.ResolverFactory(
            new ExpressionNamespaceScope(new NoServices(), null, triggerId, envelope), CancellationToken.None));

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class Trigger(IExpressionNamespaceResolver resolver)
    {
        public object? this[string key]
        {
            get
            {
                var result = resolver.Resolve([key]);
                result.Found.Should().BeTrue("every key the check accepts resolves, to null when the envelope lacks it");
                return result.Value;
            }
        }
    }

    private static NamespacePathCheckAnswer Check(params string[] segments) =>
        ReeveExpressionNamespaces.Trigger.StaticCheck.CheckWithKeyType(segments);

    [Fact]
    public async Task Every_payload_key_becomes_a_trigger_field_of_its_own_kind()
    {
        var context = await ProjectAsync(Guid.NewGuid(), new TriggerEnvelope(FiredAt, new Dictionary<string, object?>
        {
            ["deviceId"] = "6f3c1d20-0000-0000-0000-000000000000",
            ["eventType"] = "camera.objectDetected",
            ["eventId"] = "1756069834.11-abc123",
            ["objectClass"] = "person",
            ["zone"] = "driveway",
            ["confidence"] = 0.87,
            ["matched"] = true,
            ["plate"] = null,
        }));

        ((JsonElement)context["zone"]!).GetString().Should().Be("driveway");
        ((JsonElement)context["eventId"]!).GetString().Should().Be("1756069834.11-abc123");
        ((JsonElement)context["confidence"]!).GetDouble().Should().Be(0.87,
            "a number must not arrive as a string — ${trigger.confidence} >= 0.9 has to compare numerically");
        ((JsonElement)context["matched"]!).GetBoolean().Should().BeTrue();
        context["plate"].Should().BeNull("a null member reads as a Json? null, as an absent key does");
    }

    [Fact]
    public async Task The_reserved_keys_are_the_hosts_even_when_the_plugin_sends_its_own()
    {
        var triggerId = Guid.Parse("11111111-2222-3333-4444-555555555555");

        var context = await ProjectAsync(triggerId, new TriggerEnvelope(FiredAt, new Dictionary<string, object?>
        {
            ["id"] = "99999999-9999-9999-9999-999999999999",
            ["firedAt"] = "1999-01-01T00:00:00Z",
            ["zone"] = "driveway",
        }));

        context["id"].Should().Be(triggerId.ToString(),
            "a plugin must not be able to misattribute a run");
        context["firedAt"].Should().Be(FiredAt);
        ((JsonElement)context["zone"]!).GetString().Should().Be("driveway",
            "overwriting the reserved keys must not cost the rest of the payload");
    }

    [Fact]
    public async Task A_trigger_that_supplies_no_payload_still_gets_the_reserved_keys()
    {
        var triggerId = Guid.NewGuid();

        var context = await ProjectAsync(triggerId, new TriggerEnvelope(FiredAt, TriggerEnvelope.EmptyPayload));

        context["id"].Should().Be(triggerId.ToString());
        context["firedAt"].Should().Be(FiredAt);
        context["zone"].Should().BeNull("a key the envelope does not hold reads as null");
    }

    [Fact]
    public async Task A_run_with_no_trigger_at_all_reads_null_for_every_key()
    {
        var context = await ProjectAsync(null, null);

        context["id"].Should().BeNull("a manual run and a sub-canvas have no trigger fields to read");
        context["firedAt"].Should().BeNull();
        context["zone"].Should().BeNull();
    }

    [Fact]
    public void The_check_types_the_reserved_keys_and_every_payload_key()
    {
        Check("id").Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String?"));
        Check("firedAt").Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "DateTime?"));
        Check("zone").Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Json?"));
    }

    [Fact]
    public async Task The_id_leaf_names_the_trigger_and_repeats_across_fires()
    {
        var triggerId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        var firstFire = await ProjectAsync(triggerId, new TriggerEnvelope(FiredAt, new Dictionary<string, object?>
        {
            ["zone"] = "driveway",
        }));
        var secondFire = await ProjectAsync(triggerId, new TriggerEnvelope(FiredAt.AddMinutes(17), new Dictionary<string, object?>
        {
            ["zone"] = "backyard",
        }));

        secondFire["firedAt"].Should().NotBe(firstFire["firedAt"],
            "these have to be two distinct fires, or the id comparison below proves nothing");
        secondFire["id"].Should().Be(firstFire["id"])
            .And.Be(triggerId.ToString(),
                "the leaf carries the trigger row's id, so two executions of one trigger are indistinguishable by it");

        TriggerPayloadField.ReservedIdDescription.Should().NotMatchRegex(@"(?i)\brun\b",
            "an operator told this is a run identifier will key correlation on a value every fire repeats");
        TriggerPayloadField.ReservedIdDescription.Should().Contain("every fire",
            "the description has to state the repetition this test just measured");
    }

    [Fact]
    public async Task A_payload_with_no_trigger_id_still_cannot_supply_its_own_id()
    {
        var context = await ProjectAsync(null, new TriggerEnvelope(FiredAt, new Dictionary<string, object?>
        {
            ["id"] = "99999999-9999-9999-9999-999999999999",
        }));

        context["id"].Should().BeNull(
            "the host has no id to give, and that is not licence for the plugin to supply one");
    }
}
