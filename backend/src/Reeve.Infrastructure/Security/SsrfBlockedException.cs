using System.Net;

namespace Reeve.Infrastructure.Security;

public enum SsrfBlockReason
{
    Unspecified = 0,

    NotAbsoluteUri,
    NonHttpScheme,
    EmbeddedCredentials,
    HostNotAllowlisted,
    DnsUnresolvable,
    BlockedPrivateIp
}

public sealed class SsrfBlockedException : Exception
{
    public SsrfBlockedException(string message) : base(message)
    {
        Host = string.Empty;
    }

    public SsrfBlockedException(string message, Exception inner) : base(message, inner)
    {
        Host = string.Empty;
    }

    public SsrfBlockedException(SsrfBlockReason reason, string host, int? port, IPAddress? resolvedIp, string message)
        : base(message)
    {
        Reason = reason;
        Host = host ?? string.Empty;
        Port = port;
        ResolvedIp = resolvedIp;
    }

    public SsrfBlockReason Reason { get; }

    public string Host { get; }

    public int? Port { get; }

    public IPAddress? ResolvedIp { get; }

    private string HostAndPort => Port is null or 80 or 443 ? Host : $"{Host}:{Port}";

    public string RefusalDetail => Reason == SsrfBlockReason.HostNotAllowlisted
        ? $"The egress allowlist does not let '{HostAndPort}' through. Add it in the panel, or in Managed:Egress where egress is managed."
        : Message;
}
