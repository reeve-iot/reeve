namespace Reeve.Contracts;

public sealed record DependentResponse(string Kind, Guid Id, string Name)
{
    public bool BlocksDeletion { get; init; }
}
