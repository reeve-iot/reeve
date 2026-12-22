using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Reeve.Tests.Shared;

internal static class SiloPorts
{
    private const int First = 20000;

    private const int Count = 12000;

    private static int handedOut = Random.Shared.Next(Count);

    public static int Next()
    {
        for (var attempt = 0; attempt < Count; attempt++)
        {
            var port = First + (int)((uint)Interlocked.Increment(ref handedOut) % Count);
            if (IsFree(port))
            {
                return port;
            }
        }

        throw new InvalidOperationException($"No port from {First} to {First + Count - 1} is free for a silo.");
    }

    public static string NextSetting() => Next().ToString(CultureInfo.InvariantCulture);

    private static bool IsFree(int port)
    {
        using var listener = new TcpListener(IPAddress.Any, port);
        try
        {
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
