using Net.Codecrete.QrCodeGenerator;

namespace Reeve.Mobile.Core.Qr;

public sealed class QrMatrix
{
    public const int DefaultQuietZoneModules = 4;

    private readonly bool[] _modules;

    private QrMatrix(bool[] modules, int payloadSize, int quietZone, int version, int mask)
    {
        _modules = modules;
        PayloadSize = payloadSize;
        QuietZone = quietZone;
        Size = payloadSize + (quietZone * 2);
        Version = version;
        Mask = mask;
    }

    public int Size { get; }

    public int PayloadSize { get; }

    public int QuietZone { get; }

    public int Version { get; }

    public int Mask { get; }

    public bool this[int x, int y]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(x);
            ArgumentOutOfRangeException.ThrowIfNegative(y);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, Size);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Size);
            return _modules[(y * Size) + x];
        }
    }

    public static QrMatrix Encode(string text, int quietZoneModules = DefaultQuietZoneModules)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegative(quietZoneModules);

        QrCode code = QrCode.EncodeText(text, QrCode.Ecc.Medium);

        int payloadSize = code.Size;
        int size = payloadSize + (quietZoneModules * 2);
        var modules = new bool[size * size];

        for (int y = 0; y < payloadSize; y++)
        {
            int rowOffset = ((y + quietZoneModules) * size) + quietZoneModules;
            for (int x = 0; x < payloadSize; x++)
            {
                modules[rowOffset + x] = code.GetModule(x, y);
            }
        }

        return new QrMatrix(modules, payloadSize, quietZoneModules, code.Version, code.Mask);
    }
}
