using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Reeve.Api.Diagnostics;

namespace Reeve.Api.IntegrationTests.Diagnostics;

public sealed class DiagnosticsLogBufferCapacityTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 5, 22, 12, 0, 0, TimeSpan.Zero);

    private static DiagnosticsLogEntry MakeEntry(
        int index = 0,
        int sizeBytes = 100,
        string? message = null,
        DateTimeOffset? timestamp = null)
    {
        return new DiagnosticsLogEntry(
            timestamp ?? BaseTime.AddMilliseconds(index),
            "Information",
            message ?? $"entry-{index}",
            null,
            new Dictionary<string, string?>(),
            sizeBytes);
    }

    [Fact]
    public void New_buffer_is_empty()
    {
        var buffer = new DiagnosticsLogBuffer();

        buffer.Count.Should().Be(0);
        buffer.CurrentBytes.Should().Be(0);
    }

    [Fact]
    public void Buffer_exposes_default_caps()
    {
        var buffer = new DiagnosticsLogBuffer();

        buffer.MaxLines.Should().Be(DiagnosticsLogBuffer.DefaultMaxLines);
        buffer.MaxBytes.Should().Be(DiagnosticsLogBuffer.DefaultMaxBytes);
    }

    [Fact]
    public void Custom_caps_are_honoured()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 10, maxBytes: 1024);

        buffer.MaxLines.Should().Be(10);
        buffer.MaxBytes.Should().Be(1024);
    }

    [Fact]
    public void Clear_resets_count_and_bytes()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 100_000);
        buffer.Append(MakeEntry(1, sizeBytes: 50));
        buffer.Append(MakeEntry(2, sizeBytes: 50));

        buffer.Clear();

        buffer.Count.Should().Be(0);
        buffer.CurrentBytes.Should().Be(0);
    }

    [Fact]
    public void Append_beyond_max_lines_evicts_oldest_entries()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 10, maxBytes: 10_000_000);
        for (var i = 0; i < 15; i++)
        {
            buffer.Append(MakeEntry(i, sizeBytes: 10));
        }

        buffer.Count.Should().Be(10);
        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);
        snapshot.Should().HaveCount(10);
        snapshot.First().Message.Should().Be("entry-5");
        snapshot.Last().Message.Should().Be("entry-14");
    }

    [Fact]
    public void Append_exactly_at_max_lines_does_not_evict()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 3, maxBytes: 10_000_000);
        buffer.Append(MakeEntry(1, sizeBytes: 10));
        buffer.Append(MakeEntry(2, sizeBytes: 10));
        buffer.Append(MakeEntry(3, sizeBytes: 10));

        buffer.Count.Should().Be(3);
        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);
        snapshot.Select(e => e.Message).Should().Equal("entry-1", "entry-2", "entry-3");
    }

    [Fact]
    public void Append_beyond_max_bytes_evicts_oldest_entries_until_within_cap()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 250);
        buffer.Append(MakeEntry(1, sizeBytes: 60));
        buffer.Append(MakeEntry(2, sizeBytes: 60));
        buffer.Append(MakeEntry(3, sizeBytes: 60));
        buffer.Append(MakeEntry(4, sizeBytes: 60));
        buffer.Append(MakeEntry(5, sizeBytes: 60));

        buffer.CurrentBytes.Should().BeLessThanOrEqualTo(250);
        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);
        snapshot.Should().NotContain(e => e.Message == "entry-1");
        snapshot.Should().Contain(e => e.Message == "entry-5");
    }

    [Fact]
    public void Append_with_single_entry_larger_than_byte_cap_is_still_retained()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 100);
        var huge = MakeEntry(1, sizeBytes: 10_000, message: "huge");

        buffer.Append(huge);

        buffer.Count.Should().Be(1);
        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);
        snapshot.Should().ContainSingle().Which.Message.Should().Be("huge");
    }

    [Fact]
    public void Append_after_oversize_entry_evicts_oversize_entry()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 100);
        buffer.Append(MakeEntry(1, sizeBytes: 10_000, message: "huge"));

        buffer.Append(MakeEntry(2, sizeBytes: 50, message: "small"));

        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);
        snapshot.Should().NotContain(e => e.Message == "huge");
        snapshot.Should().ContainSingle().Which.Message.Should().Be("small");
        buffer.CurrentBytes.Should().BeLessThanOrEqualTo(100);
    }

    [Fact]
    public void Append_with_max_lines_two_evicts_first_when_third_arrives()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 2, maxBytes: 10_000_000);
        buffer.Append(MakeEntry(1));
        buffer.Append(MakeEntry(2));
        buffer.Append(MakeEntry(3));

        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);
        snapshot.Select(e => e.Message).Should().Equal("entry-2", "entry-3");
    }

    [Fact]
    public void Snapshot_with_null_since_returns_all_entries()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 10_000_000);
        buffer.Append(MakeEntry(1));
        buffer.Append(MakeEntry(2));
        buffer.Append(MakeEntry(3));

        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);

        snapshot.Should().HaveCount(3);
    }

    [Fact]
    public void Snapshot_since_in_past_returns_all_newer_entries()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 10_000_000);
        buffer.Append(MakeEntry(1, timestamp: BaseTime.AddSeconds(1)));
        buffer.Append(MakeEntry(2, timestamp: BaseTime.AddSeconds(2)));
        buffer.Append(MakeEntry(3, timestamp: BaseTime.AddSeconds(3)));

        var snapshot = buffer.Snapshot(since: BaseTime, maxLines: 100, out _);

        snapshot.Should().HaveCount(3);
    }

    [Fact]
    public void Snapshot_since_in_future_returns_empty()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 10_000_000);
        buffer.Append(MakeEntry(1, timestamp: BaseTime.AddSeconds(1)));
        buffer.Append(MakeEntry(2, timestamp: BaseTime.AddSeconds(2)));

        var snapshot = buffer.Snapshot(since: BaseTime.AddDays(1), maxLines: 100, out _);

        snapshot.Should().BeEmpty();
    }

    [Fact]
    public void Snapshot_since_is_exclusive_of_exact_timestamp_match()
    {
        var marker = BaseTime.AddSeconds(5);
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 10_000_000);
        buffer.Append(MakeEntry(1, timestamp: marker.AddSeconds(-1), message: "before"));
        buffer.Append(MakeEntry(2, timestamp: marker, message: "at-cursor"));
        buffer.Append(MakeEntry(3, timestamp: marker.AddSeconds(1), message: "after"));

        var snapshot = buffer.Snapshot(since: marker, maxLines: 100, out _);

        snapshot.Should().ContainSingle().Which.Message.Should().Be("after");
    }

    [Fact]
    public void Snapshot_returns_most_recent_when_maxLines_smaller_than_count()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 10_000_000);
        for (var i = 0; i < 10; i++)
        {
            buffer.Append(MakeEntry(i));
        }

        var snapshot = buffer.Snapshot(since: null, maxLines: 3, out var truncated);

        snapshot.Should().HaveCount(3);
        snapshot.Select(e => e.Message).Should().Equal("entry-7", "entry-8", "entry-9");
        truncated.Should().BeTrue();
    }

    [Fact]
    public void Snapshot_truncated_flag_is_false_when_all_entries_returned()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 100, maxBytes: 10_000_000);
        buffer.Append(MakeEntry(1));
        buffer.Append(MakeEntry(2));

        _ = buffer.Snapshot(since: null, maxLines: 100, out var truncated);

        truncated.Should().BeFalse();
    }

    [Fact]
    public async Task Concurrent_appends_produce_consistent_final_state()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 10_000, maxBytes: 100_000_000);
        const int taskCount = 32;
        const int perTask = 100;

        var tasks = Enumerable.Range(0, taskCount).Select(taskIndex => Task.Run(() =>
        {
            for (var i = 0; i < perTask; i++)
            {
                buffer.Append(MakeEntry(taskIndex * 1000 + i, sizeBytes: 50));
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        buffer.Count.Should().Be(taskCount * perTask);
        var snapshot = buffer.Snapshot(since: null, maxLines: 100_000, out _);
        snapshot.Should().HaveCount(taskCount * perTask);
        snapshot.Sum(e => e.SizeBytes).Should().Be((int)buffer.CurrentBytes);
    }

    [Fact]
    public async Task Concurrent_appends_with_tight_cap_keeps_count_within_cap()
    {
        var buffer = new DiagnosticsLogBuffer(maxLines: 50, maxBytes: 10_000_000);
        const int taskCount = 16;
        const int perTask = 50;

        var tasks = Enumerable.Range(0, taskCount).Select(taskIndex => Task.Run(() =>
        {
            for (var i = 0; i < perTask; i++)
            {
                buffer.Append(MakeEntry(taskIndex * 1000 + i, sizeBytes: 25));
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        buffer.Count.Should().BeLessThanOrEqualTo(50);
        var snapshot = buffer.Snapshot(since: null, maxLines: 1000, out _);
        snapshot.Should().HaveCountLessThanOrEqualTo(50);
        snapshot.Sum(e => e.SizeBytes).Should().Be((int)buffer.CurrentBytes);
    }
}
