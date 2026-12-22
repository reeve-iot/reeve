using Orleans;
using Orleans.Concurrency;

namespace Reeve.Infrastructure.Authentication.OidcRefresh;

[Alias("reeve.auth.IOidcSessionRefreshGrain")]
internal interface IOidcSessionRefreshGrain : IGrainWithStringKey
{
    [OneWay]
    [Alias("Refresh")]
    Task Refresh();
}
