using System.Collections.Generic;
using AwesomeAssertions;
using Reeve.Api.Diagnostics;

namespace Reeve.Api.IntegrationTests.Diagnostics;

public sealed class DiagnosticsLogBufferTests
{
    private static readonly IReadOnlyDictionary<string, string?> NoProps =
        new Dictionary<string, string?>(0);

    [Fact]
    public void Constructor_with_zero_or_negative_caps_throws()
    {
        Action zeroLines = () => _ = new DiagnosticsLogBuffer(0, 1024);
        zeroLines.Should().Throw<ArgumentOutOfRangeException>();

        Action negativeLines = () => _ = new DiagnosticsLogBuffer(-1, 1024);
        negativeLines.Should().Throw<ArgumentOutOfRangeException>();

        Action zeroBytes = () => _ = new DiagnosticsLogBuffer(10, 0);
        zeroBytes.Should().Throw<ArgumentOutOfRangeException>();

        Action negativeBytes = () => _ = new DiagnosticsLogBuffer(10, -1);
        negativeBytes.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Append_below_caps_retains_all_entries_in_order()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 10, maxBytes: 1024 * 1024);

        for (var i = 0; i < 5; i++)
        {
            buffer.Append(MakeEntry($"msg-{i}", offsetSeconds: i));
        }

        buffer.Count.Should().Be(5);
        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out var truncated);
        truncated.Should().BeFalse();
        snapshot.Select(e => e.Message).Should().Equal("msg-0", "msg-1", "msg-2", "msg-3", "msg-4");
    }

    [Fact]
    public void Append_above_line_cap_evicts_oldest_entries()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 3, maxBytes: 1024 * 1024);

        for (var i = 0; i < 5; i++)
        {
            buffer.Append(MakeEntry($"msg-{i}", offsetSeconds: i));
        }

        buffer.Count.Should().Be(3);
        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);
        snapshot.Select(e => e.Message).Should().Equal("msg-2", "msg-3", "msg-4");
    }

    [Fact]
    public void Append_above_byte_cap_evicts_oldest_entries()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 1000, maxBytes: 250);

        buffer.Append(MakeEntry(new string('a', 100), offsetSeconds: 0));
        buffer.Append(MakeEntry(new string('b', 100), offsetSeconds: 1));
        buffer.Append(MakeEntry(new string('c', 100), offsetSeconds: 2));

        buffer.Count.Should().Be(1, "the byte cap forces eviction even though the line cap is generous");
        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);
        snapshot.Single().Message.Should().StartWith("c");
    }

    [Fact]
    public void Append_with_single_entry_larger_than_byte_cap_is_still_retained()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 10, maxBytes: 1024);

        buffer.Append(MakeEntry(new string('x', 5000), offsetSeconds: 0));

        buffer.Count.Should().Be(1, "a lone over-cap entry must still be retained");
        buffer.CurrentBytes.Should().BeGreaterThan(buffer.MaxBytes,
            "the buffer accepts the over-cap entry but accepts no more until it is evicted");
    }

    [Fact]
    public void Append_dual_cap_interaction_evicts_until_both_caps_satisfied()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 3, maxBytes: 600);

        for (var i = 0; i < 4; i++)
        {
            buffer.Append(MakeEntry(new string('m', 100), offsetSeconds: i));
        }

        buffer.Count.Should().Be(3, "line cap is the binding constraint");
        buffer.CurrentBytes.Should().BeLessThanOrEqualTo(buffer.MaxBytes);
    }

    [Fact]
    public void Snapshot_with_since_filter_returns_only_strictly_newer_entries()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 1024 * 1024);
        var baseTime = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        buffer.Append(MakeEntryAt("a", baseTime));
        buffer.Append(MakeEntryAt("b", baseTime.AddSeconds(1)));
        buffer.Append(MakeEntryAt("c", baseTime.AddSeconds(2)));

        var snapshot = buffer.Snapshot(since: baseTime.AddSeconds(1), maxLines: 100, out var truncated);

        truncated.Should().BeFalse();
        snapshot.Select(e => e.Message).Should().Equal("c");
    }

    [Fact]
    public void Snapshot_with_since_filter_excludes_exact_timestamp_match()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 1024 * 1024);
        var ts = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        buffer.Append(MakeEntryAt("a", ts));

        var snapshot = buffer.Snapshot(since: ts, maxLines: 100, out _);
        snapshot.Should().BeEmpty("`since` is exclusive — equal timestamps are filtered out");
    }

    [Fact]
    public void Snapshot_max_lines_returns_most_recent_and_signals_truncation()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 1024 * 1024);
        for (var i = 0; i < 10; i++)
        {
            buffer.Append(MakeEntry($"msg-{i}", offsetSeconds: i));
        }

        var snapshot = buffer.Snapshot(since: null, maxLines: 3, out var truncated);

        truncated.Should().BeTrue();
        snapshot.Select(e => e.Message).Should().Equal("msg-7", "msg-8", "msg-9");
    }

    [Fact]
    public void Snapshot_with_max_lines_zero_or_negative_returns_empty()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 10, maxBytes: 1024);
        buffer.Append(MakeEntry("hi", offsetSeconds: 0));

        buffer.Snapshot(since: null, maxLines: 0, out var truncated0).Should().BeEmpty();
        truncated0.Should().BeFalse();

        buffer.Snapshot(since: null, maxLines: -1, out var truncatedNeg).Should().BeEmpty();
        truncatedNeg.Should().BeFalse();
    }

    [Fact]
    public void Snapshot_preserves_ascending_timestamp_order()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 1024 * 1024);
        for (var i = 0; i < 5; i++)
        {
            buffer.Append(MakeEntry($"msg-{i}", offsetSeconds: i));
        }

        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);

        snapshot.Select(e => e.TimestampUtc).Should().BeInAscendingOrder();
    }

    [Fact]
    public void Clear_empties_the_buffer_and_resets_byte_accounting()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 1024 * 1024);
        buffer.Append(MakeEntry("a", offsetSeconds: 0));
        buffer.Append(MakeEntry("b", offsetSeconds: 1));

        buffer.Clear();

        buffer.Count.Should().Be(0);
        buffer.CurrentBytes.Should().Be(0);
        buffer.Snapshot(since: null, maxLines: 100, out _).Should().BeEmpty();
    }

    [Fact]
    public void Append_null_entry_throws()
    {
        var buffer = new DiagnosticsLogBuffer();
        Action act = () => buffer.Append(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Default_constructor_uses_documented_defaults()
    {
        var buffer = new DiagnosticsLogBuffer();
        buffer.MaxLines.Should().Be(DiagnosticsLogBuffer.DefaultMaxLines);
        buffer.MaxBytes.Should().Be(DiagnosticsLogBuffer.DefaultMaxBytes);
    }

    [Fact]
    public async Task Concurrent_appends_do_not_corrupt_state()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 5000, maxBytes: 64L * 1024 * 1024);
        const int taskCount = 16;
        const int perTask = 200;

        var tasks = new List<Task>();
        for (var t = 0; t < taskCount; t++)
        {
            var local = t;
            tasks.Add(Task.Run(() =>
            {
                for (var i = 0; i < perTask; i++)
                {
                    buffer.Append(MakeEntry($"task-{local}-msg-{i}", offsetSeconds: i));
                }
            }));
        }
        await Task.WhenAll(tasks);

        buffer.Count.Should().Be(taskCount * perTask);
        var snapshot = buffer.Snapshot(since: null, maxLines: int.MaxValue, out _);
        snapshot.Count.Should().Be(taskCount * perTask);
        snapshot.Sum(e => (long)e.SizeBytes).Should().Be(buffer.CurrentBytes);
    }

    private static DiagnosticsLogEntry MakeEntry(string message, int offsetSeconds)
    {
        var ts = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero).AddSeconds(offsetSeconds);
        return MakeEntryAt(message, ts);
    }

    private static DiagnosticsLogEntry MakeEntryAt(string message, DateTimeOffset ts)
    {
        var size = DiagnosticsLogBuffer.PerEntryOverheadBytes + message.Length;
        return new DiagnosticsLogEntry(ts, "Information", message, Exception: null, NoProps, size);
    }
}
