namespace Reeve.Infrastructure.Cameras;

public readonly record struct H264SequenceParameterSet(
    byte ProfileIdc,
    byte ConstraintFlags,
    byte LevelIdc,
    int Width,
    int Height);

public static class H264SequenceParameterSetReader
{
    private static readonly int[] ProfilesWithChromaBlock =
        [100, 110, 122, 244, 44, 83, 86, 118, 128, 138, 139, 134, 135];

    public static bool TryParse(ReadOnlySpan<byte> nal, out H264SequenceParameterSet sps)
    {
        sps = default;
        if (nal.Length < 4 || (nal[0] & 0x1F) != 7)
        {
            return false;
        }

        try
        {
            sps = Parse(nal);
            return sps.Width > 0 && sps.Height > 0;
        }
        catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static void ReadChromaBlock(ref BitReader reader, out int chromaFormatIdc, out bool separateColourPlane)
    {
        chromaFormatIdc = (int)reader.ReadUnsigned();
        separateColourPlane = chromaFormatIdc == 3 && reader.ReadBit();
        reader.ReadUnsigned();
        reader.ReadUnsigned();
        reader.ReadBit();
        if (reader.ReadBit())
        {
            SkipScalingLists(ref reader, chromaFormatIdc == 3 ? 12 : 8);
        }
    }

    private static void SkipPictureOrderCount(ref BitReader reader)
    {
        var pictureOrderCountType = reader.ReadUnsigned();
        if (pictureOrderCountType == 0)
        {
            reader.ReadUnsigned();
        }
        else if (pictureOrderCountType == 1)
        {
            reader.ReadBit();
            reader.ReadSigned();
            reader.ReadSigned();
            var cycleLength = reader.ReadUnsigned();
            for (var i = 0UL; i < cycleLength; i++)
            {
                reader.ReadSigned();
            }
        }
    }

    private static H264SequenceParameterSet Parse(ReadOnlySpan<byte> nal)
    {
        var (profileIdc, constraints, levelIdc) = (nal[1], nal[2], nal[3]);
        var reader = new BitReader(Unescape(nal[4..]));

        reader.ReadUnsigned();
        var chromaFormatIdc = 1;
        var separateColourPlane = false;

        if (Array.IndexOf(ProfilesWithChromaBlock, profileIdc) >= 0)
        {
            ReadChromaBlock(ref reader, out chromaFormatIdc, out separateColourPlane);
        }

        reader.ReadUnsigned();
        SkipPictureOrderCount(ref reader);

        reader.ReadUnsigned();
        reader.ReadBit();
        var widthInMacroblocks = (int)reader.ReadUnsigned() + 1;
        var heightInMapUnits = (int)reader.ReadUnsigned() + 1;
        var frameMacroblocksOnly = reader.ReadBit();
        if (!frameMacroblocksOnly)
        {
            reader.ReadBit();
        }

        reader.ReadBit();
        var (cropLeft, cropRight, cropTop, cropBottom) = (0, 0, 0, 0);
        if (reader.ReadBit())
        {
            cropLeft = (int)reader.ReadUnsigned();
            cropRight = (int)reader.ReadUnsigned();
            cropTop = (int)reader.ReadUnsigned();
            cropBottom = (int)reader.ReadUnsigned();
        }

        var monochrome = chromaFormatIdc == 0 || separateColourPlane;
        var cropUnitX = monochrome ? 1 : SubWidth(chromaFormatIdc);
        var cropUnitY = (monochrome ? 1 : SubHeight(chromaFormatIdc)) * (frameMacroblocksOnly ? 1 : 2);

        return new H264SequenceParameterSet(
            profileIdc,
            constraints,
            levelIdc,
            (widthInMacroblocks * 16) - (cropUnitX * (cropLeft + cropRight)),
            ((frameMacroblocksOnly ? 1 : 2) * heightInMapUnits * 16) - (cropUnitY * (cropTop + cropBottom)));
    }

    private static int SubWidth(int chromaFormatIdc) => chromaFormatIdc == 3 ? 1 : 2;

    private static int SubHeight(int chromaFormatIdc) => chromaFormatIdc == 1 ? 2 : 1;

    private static void SkipScalingLists(ref BitReader reader, int count)
    {
        for (var list = 0; list < count; list++)
        {
            if (!reader.ReadBit())
            {
                continue;
            }

            var size = list < 6 ? 16 : 64;
            var lastScale = 8L;
            for (var index = 0; index < size && lastScale != 0; index++)
            {
                lastScale = (lastScale + reader.ReadSigned() + 256) % 256;
            }
        }
    }

    private static byte[] Unescape(ReadOnlySpan<byte> payload)
    {
        var output = new byte[payload.Length];
        var written = 0;
        var zeros = 0;

        foreach (var current in payload)
        {
            if (zeros >= 2 && current == 0x03)
            {
                zeros = 0;
                continue;
            }

            output[written++] = current;
            zeros = current == 0 ? zeros + 1 : 0;
        }

        return output[..written];
    }

    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> data = data;
        private int position;

        public bool ReadBit()
        {
            var bit = (data[position >> 3] >> (7 - (position & 7))) & 1;
            position++;
            return bit == 1;
        }

        public ulong ReadUnsigned()
        {
            var leadingZeroes = 0;
            while (!ReadBit())
            {
                if (++leadingZeroes > 32)
                {
                    throw new ArgumentOutOfRangeException(nameof(data), "Malformed Exp-Golomb code.");
                }
            }

            var value = 0UL;
            for (var i = 0; i < leadingZeroes; i++)
            {
                value = (value << 1) | (ReadBit() ? 1UL : 0UL);
            }

            return (1UL << leadingZeroes) - 1 + value;
        }

        public long ReadSigned()
        {
            var value = ReadUnsigned();
            var magnitude = (long)((value + 1) / 2);
            return (value & 1) == 1 ? magnitude : -magnitude;
        }
    }
}
