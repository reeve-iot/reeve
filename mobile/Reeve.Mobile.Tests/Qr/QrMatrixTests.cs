using AwesomeAssertions;
using Net.Codecrete.QrCodeGenerator;
using Reeve.Mobile.Core.Qr;

namespace Reeve.Mobile.Tests;

public sealed class QrMatrixTests
{
    private const string MatterPayload = "MT:Y.K9042C00KA0648G00";

    private const int ExpectedPayloadSize = 25;
    private const int ExpectedFullSize = ExpectedPayloadSize + (2 * QrMatrix.DefaultQuietZoneModules);

    [Fact]
    public void Encode_MatterPayload_HasTheMeasuredSymbolShape()
    {
        QrMatrix matrix = QrMatrix.Encode(MatterPayload);

        matrix.PayloadSize.Should().Be(ExpectedPayloadSize);
        matrix.QuietZone.Should().Be(4, "ISO/IEC 18004 requires a 4-module light margin and this library, "
            + "unlike QRCoder's ModuleMatrix, supplies none - the adapter owns it");
        matrix.Size.Should().Be(ExpectedFullSize, "25 payload modules plus 4 quiet-zone modules on each edge");
    }

    [Fact]
    public void Encode_PayloadArea_MatchesTheLibraryModulesOneForOne()
    {
        QrCode expected = QrCode.EncodeText(MatterPayload, QrCode.Ecc.Medium);
        QrMatrix matrix = QrMatrix.Encode(MatterPayload);

        matrix.PayloadSize.Should().Be(expected.Size);

        var mismatches = new List<string>();
        for (int y = 0; y < expected.Size; y++)
        {
            for (int x = 0; x < expected.Size; x++)
            {
                bool actual = matrix[x + matrix.QuietZone, y + matrix.QuietZone];
                if (actual != expected.GetModule(x, y))
                {
                    mismatches.Add($"({x},{y}) expected {expected.GetModule(x, y)} but was {actual}");
                }
            }
        }

        mismatches.Should().BeEmpty();
    }

    [Fact]
    public void Encode_QuietZone_IsLightOnEveryEdge()
    {
        QrMatrix matrix = QrMatrix.Encode(MatterPayload);
        int q = matrix.QuietZone;
        int last = matrix.Size - 1;

        var dark = new List<string>();
        for (int y = 0; y < matrix.Size; y++)
        {
            for (int x = 0; x < matrix.Size; x++)
            {
                bool inQuietZone = x < q || y < q || x > last - q || y > last - q;
                if (inQuietZone && matrix[x, y])
                {
                    dark.Add($"({x},{y})");
                }
            }
        }

        dark.Should().BeEmpty("all four margins must be blank for a scanner to lock on");
    }

    [Fact]
    public void Encode_TopLeftFinder_IsASevenBySevenRingPlusSeparator()
    {
        QrMatrix matrix = QrMatrix.Encode(MatterPayload);
        int q = matrix.QuietZone;

        string[] expectedFinderWithSeparator =
        [
            "#######.",
            "#.....#.",
            "#.###.#.",
            "#.###.#.",
            "#.###.#.",
            "#.....#.",
            "#######.",
            "........",
        ];

        var actual = new List<string>();
        for (int y = 0; y < expectedFinderWithSeparator.Length; y++)
        {
            var row = new char[expectedFinderWithSeparator[y].Length];
            for (int x = 0; x < row.Length; x++)
            {
                row[x] = matrix[q + x, q + y] ? '#' : '.';
            }

            actual.Add(new string(row));
        }

        actual.Should().Equal(expectedFinderWithSeparator);
    }

    [Theory]
    [InlineData(MatterPayload)]
    [InlineData("REEVE-ORIENTATION-PROBE")]
    public void Indexer_IsNotTransposed(string payload)
    {
        QrCode expected = QrCode.EncodeText(payload, QrCode.Ecc.Medium);
        QrMatrix matrix = QrMatrix.Encode(payload);
        int q = matrix.QuietZone;

        int upright = 0;
        int transposed = 0;
        for (int y = 0; y < expected.Size; y++)
        {
            for (int x = 0; x < expected.Size; x++)
            {
                bool cell = matrix[x + q, y + q];
                if (cell != expected.GetModule(x, y))
                {
                    upright++;
                }

                if (cell != expected.GetModule(y, x))
                {
                    transposed++;
                }
            }
        }

        transposed.Should().BeGreaterThan(
            0,
            "the planted payload must be asymmetric about the main diagonal, otherwise this test could not "
            + "tell an upright matrix from a transposed one");
        upright.Should().Be(0, "matrix[x, y] is (column, row) with the origin top-left, exactly like GetModule");
    }

    [Fact]
    public void Encode_HonoursACustomQuietZoneWidth()
    {
        QrCode expected = QrCode.EncodeText(MatterPayload, QrCode.Ecc.Medium);

        QrMatrix none = QrMatrix.Encode(MatterPayload, quietZoneModules: 0);
        none.QuietZone.Should().Be(0);
        none.Size.Should().Be(expected.Size);
        none[0, 0].Should().BeTrue("with no margin the symbol's own top-left finder module is at the origin");

        QrMatrix wide = QrMatrix.Encode(MatterPayload, quietZoneModules: 9);
        wide.QuietZone.Should().Be(9);
        wide.Size.Should().Be(expected.Size + 18);
        wide[9, 9].Should().BeTrue();
        wide[8, 9].Should().BeFalse();
        wide[9, 8].Should().BeFalse();
    }

    [Fact]
    public void Encode_RejectsANullPayload()
    {
        Action act = () => QrMatrix.Encode(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Encode_RejectsANegativeQuietZone()
    {
        Action act = () => QrMatrix.Encode(MatterPayload, quietZoneModules: -1);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    [InlineData(ExpectedFullSize, 0)]
    [InlineData(0, ExpectedFullSize)]
    public void Indexer_RejectsCoordinatesOutsideTheSquare(int x, int y)
    {
        QrMatrix matrix = QrMatrix.Encode(MatterPayload);

        Action act = () => _ = matrix[x, y];

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
