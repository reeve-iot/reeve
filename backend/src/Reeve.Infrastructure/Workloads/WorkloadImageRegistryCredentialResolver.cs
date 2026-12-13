using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Reeve.Application.Repositories;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Infrastructure.Repositories;

namespace Reeve.Infrastructure.Workloads;

internal sealed partial class WorkloadImageRegistryCredentialResolver : IWorkloadImageRegistryCredentialResolver
{
    private const string DefaultRegistryUser = "oauth2";

    private readonly IRegistryCredentialCandidates candidateSource;
    private readonly IRepositoryCredentialStore credentialStore;
    private readonly ILogger<WorkloadImageRegistryCredentialResolver> logger;

    public WorkloadImageRegistryCredentialResolver(
        IRegistryCredentialCandidates candidateSource,
        IRepositoryCredentialStore credentialStore,
        ILogger<WorkloadImageRegistryCredentialResolver> logger)
    {
        this.candidateSource = candidateSource ?? throw new ArgumentNullException(nameof(candidateSource));
        this.credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<RegistryCredential?> ResolveAsync(string registryHost, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(registryHost))
        {
            return null;
        }

        var wanted = registryHost.Trim();

        var candidates = await candidateSource.ReadAsync(cancellationToken).ConfigureAwait(false);

        var ordered = candidates.OrderBy(c => c.Slug, StringComparer.Ordinal);

        foreach (var candidate in ordered)
        {
            if (!OciReference.TryParse($"{candidate.Slug}:latest", out var oci))
            {
                continue;
            }

            if (!string.Equals(oci.Host.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var grant = await credentialStore.GetTokenAsync(
                candidate.CredentialId, new Uri(RepositoryLocations.OciRegistry(candidate.Slug)), cancellationToken).ConfigureAwait(false);
            var token = grant.Token;
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            var (username, secret) = SplitCredential(token);
            LogFallbackCredentialResolved(logger, wanted);

            return new RegistryCredential
            {
                HostPattern = wanted,
                Username = username,
                Token = secret,
                AuthType = RegistryAuthType.Basic,
            };
        }

        return null;
    }

    private static (string User, string Secret) SplitCredential(string credential)
    {
        var idx = credential.IndexOf(':', StringComparison.Ordinal);
        return idx > 0
            ? (credential[..idx], credential[(idx + 1)..])
            : (DefaultRegistryUser, credential);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Resolved a fallback pull credential for registry host {RegistryHost} from a configured OCI plugin repository.")]
    private static partial void LogFallbackCredentialResolved(ILogger logger, string registryHost);
}
