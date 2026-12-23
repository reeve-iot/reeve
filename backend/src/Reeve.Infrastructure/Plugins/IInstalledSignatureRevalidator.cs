using Reeve.Application.Plugins;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

public readonly record struct RevalidatedSignatures(int Changed, int Unopened);

public interface IInstalledSignatureRevalidator
{
    Task<RevalidatedSignatures> RevalidateAsync(TrustedKeysConfig trusted, CancellationToken cancellationToken);

    Task<RevalidatedSignatures> RevalidateAsync(PluginRepository repository, TrustedKeysConfig trusted, CancellationToken cancellationToken);
}
