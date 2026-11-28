namespace Reeve.Adapters.Protocol.Session;

/// <summary>Thrown by <see cref="SessionProtocol.CreateSnapshotFrames"/> when one snapshot entry needs a frame larger
/// than the gateway accepts even on its own. Shrink that entry (its metadata or telemetry).</summary>
public sealed class SnapshotEntryTooLargeException(string section, int index, int frameBytes, int maxFrameBytes)
    : InvalidOperationException(
        $"Snapshot {section}[{index}] needs a {frameBytes}-byte SNAPSHOT frame on its own, above the gateway's " +
        $"{maxFrameBytes}-byte frame limit; shrink that entry (its metadata or telemetry).")
{
    /// <summary><c>devices</c> or <c>states</c>.</summary>
    public string Section { get; } = section;

    /// <summary>The entry's position in its section.</summary>
    public int Index { get; } = index;

    /// <summary>The size of a SNAPSHOT frame carrying this entry alone.</summary>
    public int FrameBytes { get; } = frameBytes;

    /// <summary>The frame limit the entry was measured against.</summary>
    public int MaxFrameBytes { get; } = maxFrameBytes;
}
