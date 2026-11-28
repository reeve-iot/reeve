namespace Reeve.Infrastructure.Security;

public sealed class EgressAllowlistProvider : IEgressAllowlistProvider
{
    private volatile EgressAllowlistSnapshot? installed;

    public EgressAllowlistSnapshot Current => installed ?? EgressAllowlistSnapshot.Empty;

    internal void Install(EgressAllowlistSnapshot snapshot) => installed = snapshot;
}
