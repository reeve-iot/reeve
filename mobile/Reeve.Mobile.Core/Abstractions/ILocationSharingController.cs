namespace Reeve.Mobile.Core.Abstractions;

public interface ILocationReportingHost
{
    bool IsPolling { get; }

    void StartPolling();

    void StopPolling();

    void RequestBackgroundAccess();
}

public interface ILocationSharingController
{
    Task ApplyAsync(CancellationToken cancellationToken);

    Task SetSharingEnabledAsync(bool enabled, CancellationToken cancellationToken);
}
