namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

public abstract record AdapterSessionLocation
{
    private AdapterSessionLocation()
    {
    }

    public sealed record Here : AdapterSessionLocation;

    public sealed record At(string ReplicaId) : AdapterSessionLocation;

    public sealed record Nowhere : AdapterSessionLocation;

    public sealed record NotKnownYet : AdapterSessionLocation;
}
