using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Reeve.PluginAbstractions;

/// <summary>Baseline facade for a plugin that opens its own TLS connection: system trust first, then the operator's
/// trusted CA list. Grants no egress, so it needs no permission code. A name mismatch is never rescued.</summary>
public interface IHostTlsTrust
{
    /// <summary>The validation callback for <see cref="SslStream"/>, <c>SocketsHttpHandler</c> and similar.</summary>
    RemoteCertificateValidationCallback ValidationCallback { get; }

    /// <summary>The same decision as a predicate, for clients that take one instead of a callback.</summary>
    bool IsTrusted(X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors);
}
