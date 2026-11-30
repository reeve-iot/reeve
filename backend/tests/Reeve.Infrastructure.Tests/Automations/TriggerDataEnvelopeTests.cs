using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerDataEnvelopeTests
{
    private static readonly Guid TriggerId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly DateTimeOffset FiredAt = new(2026, 8, 24, 23, 14, 0, TimeSpan.Zero);

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void A_trigger_with_no_payload_still_stamps_triggerId_id_and_firedAt()
    {
        var root = Parse(TriggerSyncRunner.BuildTriggerDataEnvelope(TriggerId, null, FiredAt, 1024).ToJsonString());

        root.GetProperty("triggerId").GetString().Should().Be(TriggerId.ToString());
        root.GetProperty("id").GetString().Should().Be(TriggerId.ToString());
        root.GetProperty("firedAt").GetString().Should().Be("2026-08-24T23:14:00.0000000+00:00");
    }

    [Fact]
    public void The_payload_travels_alongside_the_reserved_keys()
    {
        var payload = new Dictionary<string, object?>
        {
            ["deviceId"] = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            ["eventType"] = "camera.objectDetected",
            ["objectClass"] = "person",
            ["zone"] = """the "front" gate""",
            ["confidence"] = 0.92,
        };

        var root = Parse(TriggerSyncRunner.BuildTriggerDataEnvelope(TriggerId, payload, FiredAt, 1024).ToJsonString());

        root.GetProperty("objectClass").GetString().Should().Be("person");
        root.GetProperty("zone").GetString().Should().Be("""the "front" gate""",
            "a quoted value must be escaped, not spliced into invalid JSON");
        root.GetProperty("confidence").GetDouble().Should().BeApproximately(0.92, 0.0001);
        root.GetProperty("eventType").GetString().Should().Be("camera.objectDetected");
    }

    [Fact]
    public void A_plugin_cannot_misattribute_the_run_by_supplying_a_reserved_key()
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = "99999999-9999-9999-9999-999999999999",
            ["firedAt"] = "1999-01-01T00:00:00.0000000+00:00",
            ["zone"] = "driveway",
        };

        var root = Parse(TriggerSyncRunner.BuildTriggerDataEnvelope(TriggerId, payload, FiredAt, 1024).ToJsonString());

        root.GetProperty("id").GetString().Should().Be(TriggerId.ToString());
        root.GetProperty("firedAt").GetString().Should().Be("2026-08-24T23:14:00.0000000+00:00");
        root.GetProperty("zone").GetString().Should().Be("driveway", "the rest of the payload survives");
    }

    [Fact]
    public void A_tight_budget_truncates_the_payload_but_never_the_host_members()
    {
        var payload = new Dictionary<string, object?> { ["zone"] = new string('z', 60) };

        var root = Parse(TriggerSyncRunner.BuildTriggerDataEnvelope(TriggerId, payload, FiredAt, 20).ToJsonString());

        root.GetProperty("id").GetString().Should().Be(TriggerId.ToString());
        root.GetProperty("triggerId").GetString().Should().Be(TriggerId.ToString());
        root.GetProperty("firedAt").GetString().Should().Be("2026-08-24T23:14:00.0000000+00:00");
        root.GetProperty("zone").GetString().Should()
            .EndWith("...[truncated]", "the budget still applies to what the plugin sent");
    }

    [Fact]
    public void A_sensitive_key_is_masked_rather_than_written_into_the_suspension_outcome()
    {
        var payload = new Dictionary<string, object?> { ["X-Api-Key"] = "hunter2", ["zone"] = "driveway" };

        var root = Parse(TriggerSyncRunner.BuildTriggerDataEnvelope(TriggerId, payload, FiredAt, 1024).ToJsonString());

        root.GetProperty("X-Api-Key").GetString().Should().Be("***");
        root.GetProperty("zone").GetString().Should().Be("driveway");
    }

    private static Dictionary<string, object?> NestedSecrets() => new()
    {
        ["token"] = "TOP-SECRET",
        ["auth"] = new Dictionary<string, object?> { ["user"] = "bob", ["password"] = "NESTED-SECRET" },
        ["outer"] = new Dictionary<string, object?>
        {
            ["middle"] = new Dictionary<string, object?> { ["inner"] = new Dictionary<string, object?>
            {
                ["private_key"] = "DEEP-SECRET", ["label"] = "kept"
            } }
        },
        ["list"] = new object[] { new Dictionary<string, object?> { ["X-Api-Key"] = "ARRAY-SECRET", ["n"] = 1 } },
        ["credentials"] = new Dictionary<string, object?> { ["user"] = "SUBTREE-SECRET" },
    };

    private static readonly string[] Secrets =
        ["TOP-SECRET", "NESTED-SECRET", "DEEP-SECRET", "ARRAY-SECRET", "SUBTREE-SECRET"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_secret_at_any_depth_is_masked_and_the_rest_of_the_object_kept(bool asTheBoundKeepsIt)
    {
        var payload = asTheBoundKeepsIt
            ? Reeve.Infrastructure.Automations.Triggers.TriggerPayloadBounds.Apply(NestedSecrets(), out _, out _)
            : NestedSecrets();

        var json = TriggerSyncRunner.BuildTriggerDataEnvelope(TriggerId, payload, FiredAt, 1024).ToJsonString();
        var root = Parse(json);

        foreach (var secret in Secrets)
            json.Should().NotContain(secret);
        root.GetProperty("token").GetString().Should().Be("***");
        root.GetProperty("auth").GetProperty("password").GetString().Should().Be("***");
        root.GetProperty("auth").GetProperty("user").GetString().Should().Be("bob");
        var inner = root.GetProperty("outer").GetProperty("middle").GetProperty("inner");
        inner.GetProperty("private_key").GetString().Should().Be("***");
        inner.GetProperty("label").GetString().Should().Be("kept");
        var item = root.GetProperty("list")[0];
        item.GetProperty("X-Api-Key").GetString().Should().Be("***");
        item.GetProperty("n").GetInt32().Should().Be(1);
        root.GetProperty("credentials").GetString().Should().Be("***", "a masked key loses its whole subtree");
        root.GetProperty("triggerId").GetString().Should().Be(TriggerId.ToString());
        root.GetProperty("id").GetString().Should().Be(TriggerId.ToString());
    }

    [Fact]
    public void The_wake_a_fire_sends_carries_the_masked_envelope()
    {
        var wake = TriggerSyncRunner.BuildTriggerWakeData(TriggerId, NestedSecrets(), FiredAt, 1024);

        var json = JsonSerializer.Serialize(wake);

        foreach (var secret in Secrets)
            json.Should().NotContain(secret);
        json.Should().Contain("bob").And.Contain("kept");
    }

    [Fact]
    public void An_empty_payload_still_yields_the_object_the_caller_splices()
    {
        var root = Parse(TriggerSyncRunner.BuildTriggerDataEnvelope(
            TriggerId, new Dictionary<string, object?>(), FiredAt, 1024).ToJsonString());

        root.EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(["triggerId", "id", "firedAt"]);
    }

    [Fact]
    public void A_value_no_serializer_can_render_cannot_break_the_spliced_literal()
    {
        var cycle = new Node();
        cycle.Self = cycle;
        var payload = new Dictionary<string, object?> { ["cycle"] = cycle, ["zone"] = "driveway" };

        var root = Parse(TriggerSyncRunner.BuildTriggerDataEnvelope(TriggerId, payload, FiredAt, 1024).ToJsonString());

        root.GetProperty("cycle").GetString().Should().Be("[unserializable]");
        root.GetProperty("zone").GetString().Should().Be("driveway");
        root.GetProperty("id").GetString().Should().Be(TriggerId.ToString());
    }

    [Fact]
    public void Workflow_node_payload_fails_closed_when_the_safe_walk_cannot_parse_its_depth()
    {
        var results = new List<(int Depth, JsonObject Result)>();
        for (var depth = 1; depth <= 100; depth++)
        {
            object? nested = new Dictionary<string, object?> { ["password"] = "DEEP-SECRET" };
            for (var level = 0; level < depth; level++)
                nested = new Dictionary<string, object?> { ["level"] = nested };
            results.Add((depth, WorkflowPayloadSanitizer.Sanitize(
                new Dictionary<string, object?> { ["nested"] = nested }, 1024)));
        }

        results.Should().NotBeEmpty().And.OnlyContain(result =>
            !result.Result.ToJsonString().Contains("DEEP-SECRET", StringComparison.Ordinal));
        results.Where(result => result.Result.ToJsonString().Contains("[unserializable]", StringComparison.Ordinal))
            .Select(result => result.Depth).Should().NotBeEmpty("depths the sanitizer cannot safely walk must fail closed");
    }

    [Fact]
    public void A_secret_inside_a_deep_JsonElement_never_survives_at_any_depth()
    {
        for (var depth = 1; depth <= 100; depth++)
        {
            var json = "{\"password\":\"ELEMENT-SECRET\"}";
            for (var level = 0; level < depth; level++) json = "{\"level\":" + json + "}";
            var element = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 }).RootElement.Clone();

            var result = WorkflowPayloadSanitizer.Sanitize(new Dictionary<string, object?> { ["nested"] = element }, 1024);

            result.ToJsonString().Should().NotContain("ELEMENT-SECRET", $"depth {depth}");
        }
    }

    private sealed class Node
    {
        public Node? Self { get; set; }
    }
}
