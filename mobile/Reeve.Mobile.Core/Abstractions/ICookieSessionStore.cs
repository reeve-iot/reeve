using System.Net;

namespace Reeve.Mobile.Core.Abstractions;

public interface ICookieSessionStore
{
    CookieContainer Container { get; }

    bool HoldsSession(string baseUrl);

    Task RehydrateAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task PersistAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task ClearAsync(string baseUrl, CancellationToken cancellationToken = default);
}
