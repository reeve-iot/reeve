namespace Reeve.PluginHost.Grains.PoolCluster;

public enum CertificateRefusal
{
    NoCertificate,
    NotIssuedByTheCa,
    SubjectNotAllowed,
}

public abstract record CertificateVerdict
{
    private CertificateVerdict()
    {
    }

    public sealed record Accepted(string Subject) : CertificateVerdict;

    public sealed record Refused(CertificateRefusal Reason, string? Subject) : CertificateVerdict;
}
