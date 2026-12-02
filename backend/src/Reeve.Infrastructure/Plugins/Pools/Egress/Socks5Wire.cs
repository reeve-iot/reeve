using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal enum Socks5Reply : byte
{
    Succeeded = 0,
    GeneralFailure = 1,
    NotAllowed = 2,
    NetworkUnreachable = 3,
    HostUnreachable = 4,
    ConnectionRefused = 5,
    CommandNotSupported = 7,
    AddressTypeNotSupported = 8,
}

internal readonly record struct Socks5Credentials(byte[] Username, byte[] Password);

internal readonly record struct Socks5Request(bool IsConnect, string Host, int Port);

internal sealed class Socks5ProtocolException(string message) : Exception(message);

internal static class Socks5Wire
{
    private const byte SocksVersion = 5;
    private const byte PasswordNegotiationVersion = 1;
    private const byte PasswordMethod = 2;
    private const byte NoAcceptableMethod = 0xFF;
    private const byte ConnectCommand = 1;
    private const byte IPv4Address = 1;
    private const byte DomainAddress = 3;
    private const byte IPv6Address = 4;

    private static readonly SearchValues<byte> HostNameBytes =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-"u8);

    public static async Task<bool> ReadGreetingAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = await ReadAsync(stream, 2, cancellationToken);
        RequireVersion(header[0]);
        if (header[1] == 0)
        {
            throw new Socks5ProtocolException("The client offered no authentication method.");
        }

        var methods = await ReadAsync(stream, header[1], cancellationToken);
        return methods.Contains(PasswordMethod);
    }

    public static Task WriteMethodAsync(Stream stream, bool passwordAuthentication, CancellationToken cancellationToken) =>
        WriteAsync(stream, [SocksVersion, passwordAuthentication ? PasswordMethod : NoAcceptableMethod], cancellationToken);

    public static async Task<Socks5Credentials> ReadCredentialsAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = await ReadAsync(stream, 2, cancellationToken);
        if (header[0] != PasswordNegotiationVersion)
        {
            throw new Socks5ProtocolException(
                "The client did not speak version 1 of the username and password negotiation.");
        }

        if (header[1] == 0)
        {
            throw new Socks5ProtocolException("The client sent an empty user name.");
        }

        var username = await ReadSecretAsync(stream, header[1], cancellationToken);
        try
        {
            var passwordLength = (await ReadAsync(stream, 1, cancellationToken))[0];
            var password = await ReadSecretAsync(stream, passwordLength, cancellationToken);
            return new Socks5Credentials(username, password);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(username);
            throw;
        }
    }

    public static Task WriteAuthenticationAsync(Stream stream, bool accepted, CancellationToken cancellationToken) =>
        WriteAsync(stream, [PasswordNegotiationVersion, accepted ? (byte)0 : (byte)1], cancellationToken);

    public static async Task<Socks5Request> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = await ReadAsync(stream, 4, cancellationToken);
        RequireVersion(header[0]);
        if (header[2] != 0)
        {
            throw new Socks5ProtocolException("The client set the reserved byte of a request.");
        }

        var host = header[3] switch
        {
            IPv4Address => new IPAddress(await ReadAsync(stream, 4, cancellationToken)).ToString(),
            IPv6Address => $"[{new IPAddress(await ReadAsync(stream, 16, cancellationToken))}]",
            DomainAddress => await ReadDomainAsync(stream, cancellationToken),
            _ => throw new Socks5ProtocolException("The client sent an unknown address type."),
        };

        var port = BinaryPrimitives.ReadUInt16BigEndian(await ReadAsync(stream, 2, cancellationToken));
        if (port == 0)
        {
            throw new Socks5ProtocolException("The client asked for port 0.");
        }

        return new Socks5Request(header[1] == ConnectCommand, host, port);
    }

    public static Task WriteReplyAsync(Stream stream, Socks5Reply reply, CancellationToken cancellationToken) =>
        WriteAsync(stream, [SocksVersion, (byte)reply, 0, IPv4Address, 0, 0, 0, 0, 0, 0], cancellationToken);

    private static async Task<string> ReadDomainAsync(Stream stream, CancellationToken cancellationToken)
    {
        var length = (await ReadAsync(stream, 1, cancellationToken))[0];
        if (length == 0)
        {
            throw new Socks5ProtocolException("The client sent an empty host name.");
        }

        var name = await ReadAsync(stream, length, cancellationToken);
        if (name.AsSpan().ContainsAnyExcept(HostNameBytes))
        {
            throw new Socks5ProtocolException(
                "The client sent a domain name with a byte that is not allowed in a host name.");
        }

        var text = Encoding.ASCII.GetString(name);
        if (IPAddress.TryParse(text, out _))
        {
            throw new Socks5ProtocolException("The client sent an address as a domain name.");
        }

        return text;
    }

    private static void RequireVersion(byte version)
    {
        if (version != SocksVersion)
        {
            throw new Socks5ProtocolException("The client did not speak SOCKS version 5.");
        }
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        await FillAsync(stream, buffer, cancellationToken);
        return buffer;
    }

    private static async Task<byte[]> ReadSecretAsync(Stream stream, int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        try
        {
            await FillAsync(stream, buffer, cancellationToken);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(buffer);
            throw;
        }

        return buffer;
    }

    private static async Task FillAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        try
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken);
        }
        catch (EndOfStreamException)
        {
            throw new Socks5ProtocolException("The client closed the connection inside a SOCKS message.");
        }
    }

    private static async Task WriteAsync(Stream stream, byte[] message, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(message, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}
