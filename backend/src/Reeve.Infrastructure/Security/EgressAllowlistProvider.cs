using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Security;

public sealed class EgressAllowlistProvider(IConfigView<EgressAllowlistSnapshot> stored) : IEgressAllowlistProvider
{
    private volatile EgressAllowlistSnapshot? declared;

    public EgressAllowlistSnapshot Current => declared ?? stored.Current;

    internal void Install(EgressAllowlistSnapshot snapshot) => declared = snapshot;
}
