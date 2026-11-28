namespace Reeve.Mobile.Core.Abstractions;

public interface IApiConfigurationStore
{
    Task<string?> GetBaseUrlAsync(CancellationToken cancellationToken = default);

    Task SetBaseUrlAsync(string baseUrl, CancellationToken cancellationToken = default);
}
