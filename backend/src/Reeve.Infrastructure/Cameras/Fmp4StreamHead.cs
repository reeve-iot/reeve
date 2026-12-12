using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Reeve.Infrastructure.Cameras;

public sealed record Fmp4StreamHead(
    byte[] InitSegment,
    int SourceLength,
    IReadOnlyList<string> MimeTypes,
    bool DescribesRealMedia)
{
    public string MimeType => MimeTypes[0];
}

public static class Fmp4StreamReader
{
    private const int VisualSampleEntryPreamble = 78;

    private const int AudioSampleEntryPreamble = 28;

    private const int VisualSampleEntryDimensions = 24;

    private const int DefaultAudioObjectType = 2;

    private const int MaxNalUnitLength = 8 * 1024 * 1024;

    private const int MaxContentTypeLength = 200;

    public static Fmp4StreamHead? TryRead(ReadOnlySpan<byte> buffer, string? advertisedContentType)
    {
        if (!TryFindTopLevelBox(buffer, "moov", out var moovStart, out var moovEnd))
        {
            return null;
        }

        var layout = ReadMoovLayout(buffer, moovStart, moovEnd);
        if (layout is null)
        {
            return null;
        }

        var declared = layout.Value.VideoCodec;
        var parameters = FindInBandParameters(buffer, moovEnd, layout.Value.NalLengthSize);

        var initSegment = buffer[..moovEnd].ToArray();
        var describesRealMedia = false;

        if (parameters is { } found && H264SequenceParameterSetReader.TryParse(found.Sps, out var sps))
        {
            declared = CodecString(layout.Value.VideoFormat, sps.ProfileIdc, sps.ConstraintFlags, sps.LevelIdc);
            initSegment = Rewrite(initSegment, layout.Value, found, sps) ?? initSegment;
            describesRealMedia = true;
        }

        return new Fmp4StreamHead(
            initSegment,
            moovEnd,
            BuildMimeTypes(declared, layout.Value.VideoCodec, layout.Value.AudioCodec, advertisedContentType),
            describesRealMedia);
    }

    private static List<string> BuildMimeTypes(
        string? preferred, string? declared, string? audio, string? advertisedContentType)
    {
        var candidates = new List<string>(4);
        AddCandidate(candidates, Compose(preferred, audio));
        AddCandidate(candidates, Compose(declared, audio));
        AddCandidate(candidates, Normalise(advertisedContentType));

        AddCandidate(candidates, Compose(preferred, audio: null));
        return candidates;
    }

    private static void AddCandidate(List<string> candidates, string? candidate)
    {
        if (candidate is not null && !candidates.Contains(candidate, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(candidate);
        }
    }

    private static string? Compose(string? video, string? audio)
    {
        var codecs = new[] { video, audio }.Where(c => c is not null).ToArray();
        return codecs.Length == 0 ? null : $"video/mp4; codecs=\"{string.Join(',', codecs)}\"";
    }

    private static string? Normalise(string? contentType) =>
        contentType is { Length: > 0 and <= MaxContentTypeLength }
        && contentType.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase)
        && contentType.Contains("codecs", StringComparison.OrdinalIgnoreCase)
            ? contentType
            : null;

    private static string CodecString(string format, byte profileIdc, byte constraints, byte levelIdc) =>
        string.Create(CultureInfo.InvariantCulture, $"{format}.{profileIdc:x2}{constraints:x2}{levelIdc:x2}");

    private readonly record struct MoovLayout(
        int MoovStart,
        int MoovEnd,
        string VideoFormat,
        string? VideoCodec,
        string? AudioCodec,
        int NalLengthSize,
        int AvcCStart,
        int AvcCLength,
        int SampleEntryStart,
        int TrackHeaderStart,
        IReadOnlyList<int> AvcCAncestors);

    private struct MoovScan
    {
        public string VideoFormat;
        public string? VideoCodec;
        public string? AudioCodec;
        public int NalLengthSize;
        public int AvcCStart;
        public int AvcCLength;
        public int SampleEntryStart;
        public int TrackHeaderStart;
        public List<int> Ancestors;
    }

    private static MoovLayout? ReadMoovLayout(ReadOnlySpan<byte> buffer, int moovStart, int moovEnd)
    {
        var scan = new MoovScan
        {
            VideoFormat = string.Empty,
            NalLengthSize = 4,
            AvcCStart = -1,
            SampleEntryStart = -1,
            TrackHeaderStart = -1,
            Ancestors = new List<int>(),
        };

        foreach (var moovChild in Children(buffer, moovStart))
        {
            if (moovChild.Type is not "trak")
            {
                continue;
            }

            ReadTrack(buffer, moovStart, moovChild, ref scan);
        }

        return scan.VideoCodec is null && scan.AudioCodec is null
            ? null
            : new MoovLayout(moovStart, moovEnd, scan.VideoFormat, scan.VideoCodec, scan.AudioCodec, scan.NalLengthSize,
                scan.AvcCStart, scan.AvcCLength, scan.SampleEntryStart, scan.TrackHeaderStart, scan.Ancestors);
    }

    private static void ReadTrack(ReadOnlySpan<byte> buffer, int moovStart, Box moovChild, ref MoovScan scan)
    {
        var header = FindChild(buffer, moovChild, "tkhd");
        var stsd = Descend(buffer, moovChild, ["mdia", "minf", "stbl", "stsd"]);
        if (stsd is not { } sampleDescription)
        {
            return;
        }

        foreach (var entry in Children(buffer, sampleDescription.BodyStart + 8, sampleDescription.End))
        {
            switch (entry.Type)
            {
                case "avc1" or "avc3":
                    ReadVideoEntry(buffer, moovStart, moovChild, header, entry, ref scan);
                    break;

                case "mp4a":
                    ReadAudioEntry(buffer, entry, ref scan);
                    break;
            }
        }
    }

    private static void ReadVideoEntry(ReadOnlySpan<byte> buffer, int moovStart, Box moovChild, Box? header, Box entry, ref MoovScan scan)
    {
        var avcC = FindChild(buffer, entry, "avcC", VisualSampleEntryPreamble);
        if (avcC is not { } configuration || configuration.Length < 13)
        {
            return;
        }

        var body = buffer[configuration.BodyStart..configuration.End];
        scan.VideoFormat = entry.Type;
        scan.VideoCodec = CodecString(entry.Type, body[1], body[2], body[3]);
        scan.NalLengthSize = (body[4] & 3) + 1;
        (scan.AvcCStart, scan.AvcCLength) = (configuration.Start, configuration.Length);
        scan.SampleEntryStart = entry.Start;
        scan.TrackHeaderStart = header?.Start ?? -1;
        scan.Ancestors = [moovStart, moovChild.Start, .. PathTo(buffer, moovChild, entry)];
    }

    private static void ReadAudioEntry(ReadOnlySpan<byte> buffer, Box entry, ref MoovScan scan)
    {
        var esds = FindChild(buffer, entry, "esds", AudioSampleEntryPreamble);
        var objectType = esds is { } descriptor
            ? ReadAudioObjectType(buffer[descriptor.BodyStart..descriptor.End])
            : DefaultAudioObjectType;
        scan.AudioCodec = string.Create(CultureInfo.InvariantCulture, $"mp4a.40.{objectType}");
    }

    private static List<int> PathTo(ReadOnlySpan<byte> buffer, Box trak, Box sampleEntry)
    {
        var chain = new List<int>();
        var current = trak;
        foreach (var name in new[] { "mdia", "minf", "stbl", "stsd" })
        {
            if (FindChild(buffer, current, name) is not { } next)
            {
                return chain;
            }

            chain.Add(next.Start);
            current = next;
        }

        chain.Add(sampleEntry.Start);
        return chain;
    }

    private static InBandParameters? FindInBandParameters(
        ReadOnlySpan<byte> buffer, int from, int nalLengthSize)
    {
        byte[]? sps = null;
        byte[]? pps = null;
        var offset = from;

        while (TryReadBoxHeader(buffer, offset, out var type, out var headerSize, out var size))
        {
            if (offset + size > buffer.Length)
            {
                break;
            }

            if (type is "mdat")
            {
                ScanNalUnits(buffer[(offset + headerSize)..(offset + (int)size)], nalLengthSize, ref sps, ref pps);
                if (sps is not null && pps is not null)
                {
                    return new InBandParameters(sps, pps);
                }
            }

            offset += (int)size;
        }

        return null;
    }

    private static void ScanNalUnits(
        ReadOnlySpan<byte> samples, int nalLengthSize, ref byte[]? sps, ref byte[]? pps)
    {
        var offset = 0;
        while (offset + nalLengthSize <= samples.Length)
        {
            var length = 0L;
            for (var i = 0; i < nalLengthSize; i++)
            {
                length = (length << 8) | samples[offset + i];
            }

            if (length is <= 0 or > MaxNalUnitLength || offset + nalLengthSize + length > samples.Length)
            {
                return;
            }

            var unit = samples.Slice(offset + nalLengthSize, (int)length);
            switch (unit[0] & 0x1F)
            {
                case 7 when sps is null:
                    sps = unit.ToArray();
                    break;
                case 8 when pps is null:
                    pps = unit.ToArray();
                    break;
            }

            if (sps is not null && pps is not null)
            {
                return;
            }

            offset += nalLengthSize + (int)length;
        }
    }

    private readonly record struct InBandParameters(byte[] Sps, byte[] Pps);

    private static byte[]? Rewrite(
        byte[] initSegment, MoovLayout layout, InBandParameters parameters, H264SequenceParameterSet sps)
    {
        if (layout.AvcCStart < 0 || layout.SampleEntryStart < 0 || layout.AvcCAncestors.Count == 0)
        {
            return null;
        }

        var configuration = BuildAvcConfiguration(parameters, sps);
        var delta = configuration.Length - layout.AvcCLength;

        var rewritten = new byte[initSegment.Length + delta];
        initSegment.AsSpan(0, layout.AvcCStart).CopyTo(rewritten);
        configuration.CopyTo(rewritten.AsSpan(layout.AvcCStart));
        initSegment.AsSpan(layout.AvcCStart + layout.AvcCLength)
            .CopyTo(rewritten.AsSpan(layout.AvcCStart + configuration.Length));

        foreach (var ancestor in layout.AvcCAncestors)
        {
            if (!TryGrowBox(rewritten, ancestor, delta))
            {
                return null;
            }
        }

        WriteDimensions(rewritten, layout, sps);
        return rewritten;
    }

    private static byte[] BuildAvcConfiguration(InBandParameters parameters, H264SequenceParameterSet sps)
    {
        var length = 8 + 11 + parameters.Sps.Length + parameters.Pps.Length;
        var box = new byte[length];
        var span = box.AsSpan();

        BinaryPrimitives.WriteUInt32BigEndian(span, (uint)length);
        "avcC"u8.CopyTo(span[4..]);
        span[8] = 1;
        span[9] = sps.ProfileIdc;
        span[10] = sps.ConstraintFlags;
        span[11] = sps.LevelIdc;
        span[12] = 0xFF;
        span[13] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(span[14..], (ushort)parameters.Sps.Length);
        parameters.Sps.CopyTo(span[16..]);

        var afterSps = 16 + parameters.Sps.Length;
        span[afterSps] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(span[(afterSps + 1)..], (ushort)parameters.Pps.Length);
        parameters.Pps.CopyTo(span[(afterSps + 3)..]);
        return box;
    }

    private static void WriteDimensions(byte[] moov, MoovLayout layout, H264SequenceParameterSet sps)
    {
        var dimensions = moov.AsSpan(layout.SampleEntryStart + 8 + VisualSampleEntryDimensions);
        BinaryPrimitives.WriteUInt16BigEndian(dimensions, (ushort)sps.Width);
        BinaryPrimitives.WriteUInt16BigEndian(dimensions[2..], (ushort)sps.Height);

        if (layout.TrackHeaderStart < 0)
        {
            return;
        }

        var body = layout.TrackHeaderStart + 8;
        var offset = body + (moov[body] == 1 ? 88 : 76);
        if (offset + 8 > moov.Length)
        {
            return;
        }

        BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(offset), (uint)sps.Width << 16);
        BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(offset + 4), (uint)sps.Height << 16);
    }

    private static bool TryGrowBox(byte[] buffer, int start, int delta)
    {
        if (start + 8 > buffer.Length)
        {
            return false;
        }

        var size = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(start, 4));
        if (size <= 1 || size + delta < 8)
        {
            return false;
        }

        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(start, 4), (uint)(size + delta));
        return true;
    }

    private static int ReadAudioObjectType(ReadOnlySpan<byte> esds)
    {
        var at = 4;
        while (at < esds.Length)
        {
            var tag = esds[at++];
            var length = 0;
            for (var read = 0; read < 4 && at < esds.Length; read++)
            {
                var current = esds[at++];
                length = (length << 7) | (current & 0x7F);
                if ((current & 0x80) == 0)
                {
                    break;
                }
            }

            if (at + length > esds.Length)
            {
                return DefaultAudioObjectType;
            }

            switch (tag)
            {
                case 0x03 when at + 3 <= esds.Length:
                    at += 3;
                    continue;
                case 0x04 when at + 13 <= esds.Length:
                    at += 13;
                    continue;
                case 0x05 when length >= 1:
                    return esds[at] >> 3;
                default:
                    at += length;
                    continue;
            }
        }

        return DefaultAudioObjectType;
    }

    private readonly record struct Box(string Type, int Start, int BodyStart, int End)
    {
        public int Length => End - Start;
    }

    private static bool TryFindTopLevelBox(ReadOnlySpan<byte> buffer, string type, out int start, out int end)
    {
        (start, end) = (0, 0);
        var offset = 0;

        while (TryReadBoxHeader(buffer, offset, out var boxType, out _, out var size))
        {
            if (offset + size > buffer.Length)
            {
                return false;
            }

            if (string.Equals(boxType, type, StringComparison.Ordinal))
            {
                (start, end) = (offset, offset + (int)size);
                return true;
            }

            offset += (int)size;
        }

        return false;
    }

    private static Box? Descend(ReadOnlySpan<byte> buffer, Box from, string[] path)
    {
        var current = from;
        foreach (var name in path)
        {
            if (FindChild(buffer, current, name) is not { } next)
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    private static Box? FindChild(ReadOnlySpan<byte> buffer, Box parent, string type, int skip = 0)
    {
        foreach (var child in Children(buffer, parent.BodyStart + skip, parent.End))
        {
            if (string.Equals(child.Type, type, StringComparison.Ordinal))
            {
                return child;
            }
        }

        return null;
    }

    private static List<Box> Children(ReadOnlySpan<byte> buffer, int parentStart)
    {
        _ = TryReadBoxHeader(buffer, parentStart, out _, out var headerSize, out var size);
        return Children(buffer, parentStart + headerSize, parentStart + (int)size);
    }

    private static List<Box> Children(ReadOnlySpan<byte> buffer, int from, int to)
    {
        var boxes = new List<Box>();
        var offset = from;

        while (offset < to && TryReadBoxHeader(buffer, offset, out var type, out var headerSize, out var size))
        {
            if (offset + size > to)
            {
                break;
            }

            boxes.Add(new Box(type, offset, offset + headerSize, offset + (int)size));
            offset += (int)size;
        }

        return boxes;
    }

    private static bool TryReadBoxHeader(
        ReadOnlySpan<byte> buffer, int offset, out string type, out int headerSize, out long size)
    {
        (type, headerSize, size) = (string.Empty, 8, 0);
        if (offset < 0 || offset + 8 > buffer.Length)
        {
            return false;
        }

        size = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(offset, 4));
        type = Encoding.ASCII.GetString(buffer.Slice(offset + 4, 4));

        if (size == 1)
        {
            if (offset + 16 > buffer.Length)
            {
                return false;
            }

            headerSize = 16;
            size = (long)BinaryPrimitives.ReadUInt64BigEndian(buffer.Slice(offset + 8, 8));
        }

        return size >= headerSize && size <= int.MaxValue;
    }
}
