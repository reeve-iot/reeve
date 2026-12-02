using System.Text;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class EgressTargets
{
    public const string Admit = "host.egress.admit";
    public const string TlsRoots = "host.tls.roots";
    public const string TlsRejected = "host.tls.rejected";
    public const string TlsAccepted = "host.tls.accepted";
}

public static class TlsReportLimits
{
    public const int HostLength = 255;
    public const int CertificateTextLength = 1024;
    public const int ThumbprintLength = 128;
    public const int ChainStatusLength = 64;
    public const int ChainStatusCount = 16;
}

public sealed record PoolEgressSettings(
    string ProxyHost,
    int ProxyPort,
    string Username,
    string Password,
    int ConnectTimeoutMs,
    long MaxResponseContentBufferBytes)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("ProxyHost = ").Append(ProxyHost)
            .Append(", ProxyPort = ").Append(ProxyPort)
            .Append(", Username = ").Append(Username)
            .Append(", Password = ***")
            .Append(", ConnectTimeoutMs = ").Append(ConnectTimeoutMs)
            .Append(", MaxResponseContentBufferBytes = ").Append(MaxResponseContentBufferBytes);
        return true;
    }
}

public sealed record EgressAdmitRequest(Guid InstanceId, string Host, int Port);

public sealed record EgressAdmitResponse(bool Admitted);

public sealed record TlsRootsResponse(string CertificatesPem);

public sealed record TlsRejectedRequest(
    Guid InstanceId,
    string Host,
    int Port,
    string Issuer,
    int PolicyErrors,
    IReadOnlyList<string> ChainStatus,
    string? Subject,
    DateTimeOffset? NotBefore,
    DateTimeOffset? NotAfter,
    string? ThumbprintSha256);

public sealed record TlsAcceptedRequest(Guid InstanceId, string Host, int Port);
