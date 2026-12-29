namespace Reeve.Infrastructure.Maintenance;

public abstract record StepOutcome
{
    private StepOutcome()
    {
    }

    public sealed record Done(string? Detail = null, TimeSpan? NextIn = null) : StepOutcome;

    public sealed record MoreToDo : StepOutcome;
}
