using System.Net;

namespace Reeve.Mobile.Core.Abstractions;

public interface ILocalNetworkPermission
{
    Task<bool> IsGrantedAsync();

    Task<bool> RequestAsync();
}

public interface IHostAddressResolver
{
    Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken);
}

public interface ILocalNetworkAccess
{
    Task<bool> IsGrantedAsync();

    Task<bool> EnsureAsync(string baseUrl, CancellationToken cancellationToken);
}
