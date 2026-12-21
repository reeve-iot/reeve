namespace Reeve.Infrastructure.BackendCluster;

public interface IApplicationClock
{
    TimeProvider Time { get; }
}

internal sealed class ApplicationClock(TimeProvider time) : IApplicationClock
{
    public TimeProvider Time { get; } = time;
}
