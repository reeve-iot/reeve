using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Reeve.Tests.Shared;

internal sealed class TestCa : IDisposable
{
    private readonly X509Certificate2 _certificate;

    public TestCa(string name = "Reeve test CA", X509Certificate2? issuer = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        AddKeyIdentifiers(request, issuer);
        var from = DateTimeOffset.UtcNow.AddDays(issuer is null ? -10 : -9);
        var to = DateTimeOffset.UtcNow.AddDays(issuer is null ? 10 : 9);
        using var created = issuer is null
            ? request.CreateSelfSigned(from, to)
            : request.Create(issuer, from, to, RandomNumberGenerator.GetBytes(16));
        _certificate = X509CertificateLoader.LoadPkcs12(
            (issuer is null ? created : created.CopyWithPrivateKey(key)).Export(X509ContentType.Pfx), password: null);
    }

    public X509Certificate2 Certificate => _certificate;

    public string Pem => _certificate.ExportCertificatePem();

    public X509Certificate2Collection AsCollection()
    {
        var roots = new X509Certificate2Collection();
        roots.Add(X509CertificateLoader.LoadCertificate(_certificate.RawData));
        return roots;
    }

    public TestCa Intermediate(string name = "Reeve test intermediate") => new(name, _certificate);

    public X509Certificate2 IssueServer(string dnsName = "localhost", bool expired = false, bool clientAuthOnly = false)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={dnsName}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(dnsName);
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var usage = clientAuthOnly ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1";
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        AddKeyIdentifiers(request, _certificate);
        var from = DateTimeOffset.UtcNow.AddDays(expired ? -4 : -1);
        var to = DateTimeOffset.UtcNow.AddDays(expired ? -2 : 1);
        using var signed = request.Create(_certificate, from, to, RandomNumberGenerator.GetBytes(16));
        return X509CertificateLoader.LoadPkcs12(signed.CopyWithPrivateKey(key).Export(X509ContentType.Pfx), password: null);
    }

    public void Dispose() => _certificate.Dispose();

    private static void AddKeyIdentifiers(CertificateRequest request, X509Certificate2? issuer)
    {
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (issuer is not null)
        {
            request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, includeKeyIdentifier: true, includeIssuerAndSerial: false));
        }
    }
}

internal sealed class LoopbackTlsServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly SslStreamCertificateContext _context;
    private int _requests;
    private int _abandoned;
    private int _resumptionOffers;

    public LoopbackTlsServer(X509Certificate2 leaf, params X509Certificate2[] sentIntermediates)
    {
        _context = SslStreamCertificateContext.Create(leaf, [.. sentIntermediates], offline: true);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_cts.Token);
    }

    public int Port { get; }

    public int Requests => Volatile.Read(ref _requests);

    public int Abandoned => Volatile.Read(ref _abandoned);

    public int ResumptionOffers => Volatile.Read(ref _resumptionOffers);

    public async Task<bool> WaitForOutcomeAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Requests == 0 && Abandoned == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        return Requests > 0;
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(cancellationToken);
                _ = ServeAsync(client, cancellationToken);
            }
        }
        catch
        {
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            var received = false;
            try
            {
                if (await OffersResumptionAsync(client.Client, cancellationToken))
                {
                    Interlocked.Increment(ref _resumptionOffers);
                }

                await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions { ServerCertificateContext = _context }, cancellationToken);
                var buffer = new byte[4096];
                received = await ssl.ReadAsync(buffer, cancellationToken) > 0;
                if (!received)
                {
                    return;
                }

                Interlocked.Increment(ref _requests);
                var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                await ssl.WriteAsync(response, cancellationToken);
                await ssl.FlushAsync(cancellationToken);
            }
            catch
            {
            }
            finally
            {
                if (!received)
                {
                    Interlocked.Increment(ref _abandoned);
                }
            }
        }
    }

    private static async Task<bool> OffersResumptionAsync(Socket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await socket.ReceiveAsync(buffer, SocketFlags.Peek, cancellationToken);
            if (read == 0)
            {
                return false;
            }

            if (read >= 5 && read >= 5 + ((buffer[3] << 8) | buffer[4]))
            {
                return ClientHelloOffersResumption(buffer.AsSpan(0, read));
            }

            await Task.Delay(5, cancellationToken);
        }
    }

    private static bool ClientHelloOffersResumption(ReadOnlySpan<byte> record)
    {
        const int PreSharedKey = 41;
        var at = 5 + 4 + 2 + 32;
        at += 1 + record[at];
        at += 2 + ((record[at] << 8) | record[at + 1]);
        at += 1 + record[at];
        var end = at + 2 + ((record[at] << 8) | record[at + 1]);
        at += 2;
        while (at + 4 <= end)
        {
            if (((record[at] << 8) | record[at + 1]) == PreSharedKey)
            {
                return true;
            }

            at += 4 + ((record[at + 2] << 8) | record[at + 3]);
        }

        return false;
    }

    public async Task<bool> ConnectAsync(string targetHost, RemoteCertificateValidationCallback validation)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, Port);
        await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = targetHost, RemoteCertificateValidationCallback = validation });
            return true;
        }
        catch (AuthenticationException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        _cts.Dispose();
    }
}
