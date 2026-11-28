using Reeve.Application.Plugins;

namespace Reeve.Infrastructure.Plugins;

public interface IInstalledSignatureRevalidator
{
    Task<int> RevalidateAsync(TrustedKeysConfig trusted, CancellationToken cancellationToken);
}
