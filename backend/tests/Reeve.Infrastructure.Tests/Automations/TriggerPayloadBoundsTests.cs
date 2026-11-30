using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Triggers;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerPayloadBoundsTests
{
    private static Dictionary<string, object?> CameraEnvelope() => new()
    {
        ["deviceId"] = "6f3c1d20-0000-0000-0000-000000000000",
        ["eventType"] = "camera.objectDetected",
        ["eventId"] = "1756069834.11-abc123",
        ["objectClass"] = "person",
        ["zone"] = "driveway",
        ["confidence"] = 0.87,
    };

    [Fact]
    public void A_normal_camera_envelope_passes_untouched()
    {
        var kept = TriggerPayloadBounds.Apply(CameraEnvelope(), out var dropped, out var droppedCount);

        dropped.Should().BeEmpty();
        droppedCount.Should().Be(0);
        kept.Should().BeEquivalentTo(CameraEnvelope());
    }

    [Fact]
    public void An_oversized_value_loses_its_own_key_and_nothing_else()
    {
        var payload = CameraEnvelope();
        payload["blob"] = new string('x', TriggerPayloadBounds.MaxSerializedEntryBytes + 1);

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out var droppedCount);

        dropped.Should().ContainSingle().Which.Should()
            .Be(new DroppedPayloadKey("blob", TriggerPayloadDropReason.TooLarge));
        droppedCount.Should().Be(1);
        kept.Should().NotBeNull();
        kept!.Should().NotContainKey("blob");
        kept["zone"].Should().Be("driveway", "the rest of the payload survives — and so does the run");
        kept.Should().HaveCount(6);
    }

    [Fact]
    public void An_entry_of_exactly_the_byte_limit_is_kept_and_one_byte_over_is_dropped()
    {
        const string key = "k";
        var quotes = JsonSerializer.SerializeToUtf8Bytes(string.Empty).Length;
        var atLimit = new string(
            'x', TriggerPayloadBounds.MaxSerializedEntryBytes - Encoding.UTF8.GetByteCount(key) - quotes);

        (Encoding.UTF8.GetByteCount(key) + JsonSerializer.SerializeToUtf8Bytes(atLimit).Length)
            .Should().Be(TriggerPayloadBounds.MaxSerializedEntryBytes, "the fixture must sit ON the bound");

        var kept = TriggerPayloadBounds.Apply(
            new Dictionary<string, object?> { [key] = atLimit }, out var dropped, out _)!;

        dropped.Should().BeEmpty("an entry of exactly the limit fits");
        kept[key].Should().Be(atLimit);

        TriggerPayloadBounds.Apply(
            new Dictionary<string, object?> { [key] = atLimit + "x" }, out var overDropped, out _);

        overDropped.Should().ContainSingle().Which.Reason.Should().Be(TriggerPayloadDropReason.TooLarge);
    }

    [Fact]
    public void A_payload_over_the_key_count_keeps_the_first_MaxKeys_in_enumeration_order()
    {
        var payload = new Dictionary<string, object?>();
        for (var i = 0; i < TriggerPayloadBounds.MaxKeys + 5; i++)
        {
            payload[$"k{i:D2}"] = i;
        }

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out var droppedCount)!;

        kept.Should().HaveCount(TriggerPayloadBounds.MaxKeys);
        kept.Should().ContainKey("k00").And.ContainKey($"k{TriggerPayloadBounds.MaxKeys - 1:D2}");
        droppedCount.Should().Be(5);
        dropped.Should().HaveCount(5)
            .And.Contain(new DroppedPayloadKey($"k{TriggerPayloadBounds.MaxKeys:D2}", TriggerPayloadDropReason.KeyLimit));
    }

    [Theory]
    [InlineData("dictionary", """{"x":1}""")]
    [InlineData("list", "[1,2]")]
    [InlineData("array", "[1,2]")]
    [InlineData("jsonObject", """{"x":1}""")]
    [InlineData("jsonArray", "[1,2]")]
    [InlineData("record", """{"X":1}""")]
    public void A_non_scalar_value_is_kept_as_json_the_run_reads_whole(string shape, string json)
    {
        using var jsonObject = JsonDocument.Parse("""{"x":1}""");
        using var jsonArray = JsonDocument.Parse("[1,2]");

        var payload = CameraEnvelope();
        payload["box"] = shape switch
        {
            "dictionary" => new Dictionary<string, object?> { ["x"] = 1 },
            "list" => new List<int> { 1, 2 },
            "array" => new[] { 1, 2 },
            "jsonObject" => jsonObject.RootElement,
            "jsonArray" => jsonArray.RootElement,
            "record" => new Box(1),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "unknown shape"),
        };

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out var droppedCount)!;

        dropped.Should().BeEmpty();
        droppedCount.Should().Be(0);
        kept["box"].Should().BeOfType<JsonElement>("an object or an array reaches the run whole, never as a CLR type name");
        ((JsonElement)kept["box"]!).GetRawText().Should().Be(json);
        kept["zone"].Should().Be("driveway");
    }

    [Fact]
    public void A_nested_value_the_plugin_edits_after_the_fire_does_not_reach_the_run()
    {
        var inner = new List<object?> { "person" };
        var box = new Dictionary<string, object?> { ["classes"] = inner };
        var payload = CameraEnvelope();
        payload["box"] = box;

        var kept = TriggerPayloadBounds.Apply(payload, out _, out _)!;
        inner.Add("car");
        box["late"] = true;

        kept["box"].Should().BeOfType<JsonElement>("an element has no setter a block could reach either");
        ((JsonElement)kept["box"]!).GetRawText().Should().Be("""{"classes":["person"]}""");
    }

    [Fact]
    public void A_date_inside_an_object_is_kept_as_its_text()
    {
        var payload = CameraEnvelope();
        payload["box"] = new Dictionary<string, object?>
        {
            ["at"] = new DateTimeOffset(2026, 8, 24, 23, 14, 5, TimeSpan.Zero),
        };

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out _)!;

        dropped.Should().BeEmpty();
        ((JsonElement)kept["box"]!).GetProperty("at").ValueKind.Should().Be(JsonValueKind.String);
    }

    [Fact]
    public void An_oversized_object_loses_its_own_key()
    {
        var payload = CameraEnvelope();
        payload["box"] = new Dictionary<string, object?>
        {
            ["blob"] = new string('x', TriggerPayloadBounds.MaxSerializedEntryBytes),
        };

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out _)!;

        dropped.Should().ContainSingle().Which.Should()
            .Be(new DroppedPayloadKey("box", TriggerPayloadDropReason.TooLarge));
        kept.Should().NotContainKey("box");
    }

    [Fact]
    public void An_object_the_serialiser_refuses_is_dropped_as_unserialisable()
    {
        var payload = CameraEnvelope();
        payload["cycle"] = new SelfReferencing();

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out _)!;

        dropped.Should().ContainSingle().Which.Should()
            .Be(new DroppedPayloadKey("cycle", TriggerPayloadDropReason.NotSerialisable));
        kept.Should().NotContainKey("cycle");
        kept["objectClass"].Should().Be("person");
    }

    [Theory]
    [InlineData("dateTimeOffset")]
    [InlineData("dateTime")]
    public void A_date_is_dropped_because_it_would_change_kind_across_a_wait(string shape)
    {
        var payload = CameraEnvelope();
        payload["detectedAt"] = shape == "dateTimeOffset"
            ? new DateTimeOffset(2026, 8, 24, 23, 14, 5, TimeSpan.Zero)
            : new DateTime(2026, 8, 24, 23, 14, 5, DateTimeKind.Utc);

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out var droppedCount)!;

        dropped.Should().ContainSingle().Which.Should()
            .Be(new DroppedPayloadKey("detectedAt", TriggerPayloadDropReason.NotWaitStable));
        droppedCount.Should().Be(1);
        kept.Should().NotContainKey("detectedAt");
        kept["zone"].Should().Be("driveway", "one unusable timestamp must not cost the detection");

        TriggerPayloadBounds.Describe(dropped, droppedCount)
            .Should().Contain("detectedAt (a date does not survive a wait; send an ISO string or a number)",
                "the warning is the only account a plugin author gets of a rule this surprising");
    }

    [Fact]
    public void An_iso_string_or_a_unix_number_is_the_timestamp_a_plugin_can_send()
    {
        var payload = CameraEnvelope();
        payload["detectedAtIso"] = new DateTimeOffset(2026, 8, 24, 23, 14, 5, TimeSpan.Zero).ToString("O");
        payload["detectedAtUnix"] = 1787613245L;

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out _)!;

        dropped.Should().BeEmpty();
        kept["detectedAtIso"].Should().Be("2026-08-24T23:14:05.0000000+00:00");
        kept["detectedAtUnix"].Should().Be(1787613245L);
    }

    [Fact]
    public void A_non_finite_number_is_dropped_rather_than_thrown_out_of_the_fire()
    {
        var payload = CameraEnvelope();
        payload["confidence"] = double.NaN;

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out _)!;

        dropped.Should().ContainSingle().Which.Should()
            .Be(new DroppedPayloadKey("confidence", TriggerPayloadDropReason.NotSerialisable));
        kept["objectClass"].Should().Be("person", "one unusable number must not cost the detection");
    }

    [Fact]
    public void A_default_json_element_is_dropped_as_unserialisable()
    {
        var payload = CameraEnvelope();
        payload["box"] = default(JsonElement);

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out _)!;

        dropped.Should().ContainSingle().Which.Should()
            .Be(new DroppedPayloadKey("box", TriggerPayloadDropReason.NotSerialisable));
        kept["zone"].Should().Be("driveway");
    }

    [Fact]
    public void A_json_element_outlives_the_document_the_plugin_disposed()
    {
        IReadOnlyDictionary<string, object?> kept;
        using (var doc = JsonDocument.Parse("""{"plate":"WZ 1234A"}"""))
        {
            var payload = CameraEnvelope();
            payload["plate"] = doc.RootElement.GetProperty("plate");

            kept = TriggerPayloadBounds.Apply(payload, out var dropped, out _)!;
            dropped.Should().BeEmpty("a scalar element is carryable");
        }

        var plate = (JsonElement)kept["plate"]!;
        plate.GetString().Should().Be("WZ 1234A", "FireAsync returned before the run read this");
    }

    [Theory]
    [InlineData("""{"box":{"plate":"WZ 1234A","zone":"gate"}}""", """{"plate":"WZ 1234A","zone":"gate"}""")]
    [InlineData("""{"box":[{"plate":"WZ 1234A"},"gate"]}""", """[{"plate":"WZ 1234A"},"gate"]""")]
    public void A_json_object_or_array_outlives_the_document_the_plugin_disposed(string document, string expected)
    {
        IReadOnlyDictionary<string, object?> kept;
        using (var doc = JsonDocument.Parse(document))
        {
            var payload = CameraEnvelope();
            payload["box"] = doc.RootElement.GetProperty("box");

            kept = TriggerPayloadBounds.Apply(payload, out var dropped, out _)!;
            dropped.Should().BeEmpty();
        }

        ((JsonElement)kept["box"]!).GetRawText().Should().Be(expected, "FireAsync returned before the run read this");
    }

    [Fact]
    public void An_empty_key_is_dropped()
    {
        var payload = CameraEnvelope();
        payload[string.Empty] = "nowhere";

        var kept = TriggerPayloadBounds.Apply(payload, out var dropped, out _)!;

        dropped.Should().ContainSingle().Which.Should()
            .Be(new DroppedPayloadKey(string.Empty, TriggerPayloadDropReason.EmptyKey));
        kept.Should().NotContainKey(string.Empty, "dropping it and keeping it are not the same thing");
    }

    [Fact]
    public void A_flood_of_dropped_keys_is_counted_in_full_but_named_only_to_the_report_cap()
    {
        var payload = new Dictionary<string, object?>();
        for (var i = 0; i < 500; i++)
        {
            payload[$"k{i:D3}"] = double.NaN;
        }

        TriggerPayloadBounds.Apply(payload, out var dropped, out var droppedCount);

        droppedCount.Should().Be(500);
        dropped.Should().HaveCount(TriggerPayloadBounds.MaxReportedDroppedKeys);

        var described = TriggerPayloadBounds.Describe(dropped, droppedCount);
        described.Should().EndWith("and 484 more");
        described.Should().Contain("k000 (not serialisable)", "the rule that bit is the only feedback an author gets");
    }

    [Fact]
    public void A_dropped_key_with_a_huge_name_is_named_only_to_the_length_cap()
    {
        var huge = new string('k', 1_000_000);
        var payload = new Dictionary<string, object?> { [huge] = double.NaN };

        TriggerPayloadBounds.Apply(payload, out var dropped, out var droppedCount);
        var described = TriggerPayloadBounds.Describe(dropped, droppedCount);

        described.Length.Should().BeLessThan(200);
        described.Should().StartWith(new string('k', TriggerPayloadBounds.MaxReportedKeyLength) + "…");
    }

    [Fact]
    public void A_null_or_empty_payload_comes_back_null()
    {
        TriggerPayloadBounds.Apply(null, out var droppedFromNull, out var countFromNull).Should().BeNull();
        droppedFromNull.Should().BeEmpty();
        countFromNull.Should().Be(0);

        TriggerPayloadBounds.Apply(new Dictionary<string, object?>(), out var droppedFromEmpty, out _)
            .Should().BeNull();
        droppedFromEmpty.Should().BeEmpty();
    }

    [Fact]
    public void The_worst_case_payload_fits_well_inside_the_suspension_cap()
    {
        const int suspensionCapBytes = 256 * 1024;

        var worstCase = new Dictionary<string, object?>();
        for (var i = 0; i < TriggerPayloadBounds.MaxKeys; i++)
        {
            worstCase[$"k{i:D2}"] = new string('x', TriggerPayloadBounds.MaxSerializedEntryBytes - 16);
        }

        var kept = TriggerPayloadBounds.Apply(worstCase, out var dropped, out _)!;

        dropped.Should().BeEmpty("the worst case the bound admits must be admissible");
        kept.Should().HaveCount(TriggerPayloadBounds.MaxKeys);
        JsonSerializer.SerializeToUtf8Bytes(kept).Length.Should().BeLessThan(suspensionCapBytes / 4);
    }

    private sealed class SelfReferencing
    {
        public SelfReferencing Self => this;
    }

    private sealed record Box(int X);
}
