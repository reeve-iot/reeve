namespace Reeve.Infrastructure.Tests;

internal static class HttpRequestHead
{
    private const int Limit = 16384;

    public static async Task ReadAsync(Stream stream)
    {
        var buffer = new byte[Limit];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length));
            if (read == 0)
                return;
            length += read;
            if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0)
                return;
        }
    }
}
