namespace Reeve.Mobile.Core.Abstractions;

public interface ISessionManager
{
    string BaseUrl { get; }

    bool IsAuthenticated { get; }

    int SessionEpoch { get; }

    Task NotifyUnauthorizedAsync(CancellationToken cancellationToken = default);
}
