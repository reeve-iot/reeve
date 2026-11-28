using System.Collections.Generic;

namespace Reeve.Api.Diagnostics;

public sealed class DiagnosticsLogBuffer
{
    public const int DefaultMaxLines = 5000;

    public const long DefaultMaxBytes = 5L * 1024 * 1024;

    public const int PerEntryOverheadBytes = 96;

    private readonly object gate = new();
    private readonly LinkedList<DiagnosticsLogEntry> entries = new();
    private long currentBytes;

    public DiagnosticsLogBuffer()
        : this(DefaultMaxLines, DefaultMaxBytes)
    {
    }

    public DiagnosticsLogBuffer(int maxLines, long maxBytes)
    {
        if (maxLines <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLines), maxLines, "MaxLines must be positive.");
        }
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "MaxBytes must be positive.");
        }
        MaxLines = maxLines;
        MaxBytes = maxBytes;
    }

    public int MaxLines { get; }

    public long MaxBytes { get; }

    public int Count
    {
        get
        {
            lock (gate)
            {
                return entries.Count;
            }
        }
    }

    public long CurrentBytes
    {
        get
        {
            lock (gate)
            {
                return currentBytes;
            }
        }
    }

    public void Append(DiagnosticsLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (gate)
        {
            entries.AddLast(entry);
            currentBytes += entry.SizeBytes;

            while (entries.Count > 1 && (entries.Count > MaxLines || currentBytes > MaxBytes))
            {
                var oldest = entries.First!.Value;
                entries.RemoveFirst();
                currentBytes -= oldest.SizeBytes;
            }

            if (currentBytes < 0)
            {
                currentBytes = 0;
            }
        }
    }

    public IReadOnlyList<DiagnosticsLogEntry> Snapshot(DateTimeOffset? since, int maxLines, out bool truncated)
    {
        if (maxLines <= 0)
        {
            truncated = false;
            return Array.Empty<DiagnosticsLogEntry>();
        }

        lock (gate)
        {
            var matched = new List<DiagnosticsLogEntry>(Math.Min(entries.Count, maxLines));
            foreach (var entry in entries)
            {
                if (since.HasValue && entry.TimestampUtc <= since.Value)
                {
                    continue;
                }
                matched.Add(entry);
            }

            if (matched.Count <= maxLines)
            {
                truncated = false;
                return matched;
            }

            truncated = true;
            return matched.GetRange(matched.Count - maxLines, maxLines);
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            entries.Clear();
            currentBytes = 0;
        }
    }
}
