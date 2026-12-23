using Orleans;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

[Alias("reeve.workloads.IAdapterSessionGrain")]
internal interface IAdapterSessionGrain : IGrainWithGuidKey
{
    [Alias("Open")]
    Task<HeldAdapterSession?> OpenAsync(HeldAdapterSession opened);

    [Alias("Close")]
    Task CloseAsync(Guid sessionId);

    [Alias("Where"), ResponseTimeout("00:00:02")]
    Task<string?> WhereAsync();
}
