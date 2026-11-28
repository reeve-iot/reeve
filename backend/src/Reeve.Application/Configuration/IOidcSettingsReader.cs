namespace Reeve.Application.Configuration;

public interface IOidcSettingsReader
{
    Task<OidcConfig> ReadAsync(CancellationToken cancellationToken = default);
}
