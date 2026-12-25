namespace Reeve.Mobile.Core.Abstractions;

public interface ILocationReportingHost
{
    bool IsPolling { get; }

    void StartPolling();

    void StopPolling();
}

public interface ILocationSharingController
{
    Task ApplyAsync(CancellationToken cancellationToken);

    Task<bool> SetSharingEnabledAsync(bool enabled, CancellationToken cancellationToken);

    Task<bool> CanReadLocationAsync(CancellationToken cancellationToken);
}
