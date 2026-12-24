using System.Runtime.InteropServices;
using System.Text;

namespace Reeve.PluginHost.Native;

internal readonly unsafe ref struct Utf8(string text)
{
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public byte* Pointer { get; } = Copy(text);

    public static byte* Copy(string text) => (byte*)Marshal.StringToCoTaskMemUTF8(text);

    public static void Free(byte* text) => Marshal.FreeCoTaskMem((nint)text);

    public static string Read(byte* text, string name, int maxBytes = int.MaxValue)
    {
        if (text == null)
        {
            throw LibraryException.Argument($"{name} is NULL.");
        }

        try
        {
            return Strict.GetString(Start(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(text), maxBytes));
        }
        catch (DecoderFallbackException)
        {
            throw LibraryException.Argument($"{name} is not UTF-8.");
        }
    }

    public static string? ReadOptional(byte* text, string name) => text == null ? null : Read(text, name);

    public static IReadOnlyList<string> ReadList(byte** texts, string name)
    {
        var list = new List<string>();
        for (var next = texts; next != null && *next != null; next++)
        {
            list.Add(Read(*next, name));
        }

        return list;
    }

    private static ReadOnlySpan<byte> Start(ReadOnlySpan<byte> text, int maxBytes)
    {
        if (text.Length <= maxBytes)
        {
            return text;
        }

        var length = maxBytes;
        while (length > 0 && (text[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return text[..length];
    }

    public void Dispose() => Free(Pointer);
}
