namespace Reeve.Infrastructure.Security;

public interface IEgressAllowlistProvider
{
    EgressAllowlistSnapshot Current { get; }
}
