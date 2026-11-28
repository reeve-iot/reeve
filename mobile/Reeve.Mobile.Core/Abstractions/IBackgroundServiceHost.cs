namespace Reeve.Mobile.Core.Abstractions;

[Flags]
public enum BackgroundJobs
{
    None = 0,
    Location = 1,
    Delivery = 2,
    BabyMonitor = 4,
}

public interface IBackgroundServiceHost
{
    void Apply(BackgroundJobs jobs);

    BackgroundJobs Running { get; }
}

public interface IBackgroundServiceCoordinator
{
    Task ApplyAsync(CancellationToken cancellationToken);
}
