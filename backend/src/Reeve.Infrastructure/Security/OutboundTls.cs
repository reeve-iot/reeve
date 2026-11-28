using System.Net.Security;

namespace Reeve.Infrastructure.Security;

internal static class OutboundTls
{
    public static SslClientAuthenticationOptions WithoutSessionResumption(this SslClientAuthenticationOptions options)
    {
        options.AllowTlsResume = false;
        return options;
    }
}
