namespace Reeve.Infrastructure.HealthAlerts;

public interface IHealthAlertCheck
{
    string Name { get; }

    TimeSpan Every { get; }

    Task RunAsync(CancellationToken cancellationToken);
}
