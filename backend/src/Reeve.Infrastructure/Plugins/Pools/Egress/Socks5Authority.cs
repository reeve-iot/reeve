using System.Net.Sockets;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal enum Socks5Entry
{
    Entered,
    Full,
    Closed,
}

internal readonly record struct Socks5Dial(Socket? Socket, Socks5Reply Reply)
{
    public static Socks5Dial Connected(Socket socket) => new(socket, Socks5Reply.Succeeded);

    public static Socks5Dial Failed(Socks5Reply reply) =>
        reply == Socks5Reply.Succeeded
            ? throw new ArgumentException("A failed dial cannot answer success.", nameof(reply))
            : new Socks5Dial(null, reply);
}

internal interface ISocks5Authority
{
    Task<ISocks5Session?> AuthenticateAsync(byte[] username, byte[] password, CancellationToken cancellationToken);
}

internal interface ISocks5Session
{
    string Name { get; }

    CancellationToken Closed { get; }

    Socks5Entry TryEnter();

    void Exit();

    bool Admit(string host, int port);

    Task<Socks5Dial> DialAsync(string host, int port, CancellationToken cancellationToken);

    void Connected(string host, int port);

    void Ended(string host, int port, TimeSpan duration, long bytesSent, long bytesReceived);
}
