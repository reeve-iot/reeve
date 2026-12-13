using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Repositories;

internal sealed class RepositoryCredentialStore : IRepositoryCredentialStore
{
    private const string KeyDerivationPurpose = "Reeve.RepositoryCredentials.Token.v1";

    private readonly ReeveDbContext db;
    private readonly ISystemClock clock;
    private readonly IAuditWriter auditWriter;
    private readonly IDataProtector protector;
    private readonly IKnownSecretRegistry knownSecrets;
    private readonly IFeatureConfig<IndexesConfig> indexes;
    private readonly IDeploymentCapabilities capabilities;

    public RepositoryCredentialStore(
        ReeveDbContext db,
        ISystemClock clock,
        IAuditWriter auditWriter,
        IDataProtectionProvider dataProtectionProvider,
        IKnownSecretRegistry knownSecrets,
        IFeatureConfig<IndexesConfig> indexes,
        IDeploymentCapabilities capabilities)
    {
        this.capabilities = capabilities;
        this.indexes = indexes;
        this.db = db;
        this.clock = clock;
        this.auditWriter = auditWriter;
        this.knownSecrets = knownSecrets;
        protector = dataProtectionProvider.CreateProtector(KeyDerivationPurpose);
    }

    public async Task<RepositoryCredentialDto> CreateAsync(Guid userId, string host, string label, string plaintextToken, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Creating a repository credential is refused.");
        if (string.IsNullOrWhiteSpace(plaintextToken))
            throw new ArgumentException("Token is required.", nameof(plaintextToken));

        var encrypted = protector.Protect(plaintextToken);
        var credential = new RepositoryCredential(Guid.NewGuid(), host, label, encrypted, userId, clock.UtcNow);
        knownSecrets.Register($"repository-credential:{credential.Id:D}", plaintextToken);

        db.RepositoryCredentials.Add(credential);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "repository_credential.created", "RepositoryCredential", credential.Id,
                new { credential.Host, credential.Label }),
            cancellationToken);

        return ToDto(credential);
    }

    public async Task<IReadOnlyList<RepositoryCredentialDto>> ListAsync(CancellationToken cancellationToken = default)
    {
        var rows = await db.RepositoryCredentials
            .AsNoTracking()
            .OrderBy(c => c.Host).ThenBy(c => c.Label)
            .ToListAsync(cancellationToken);
        return rows.Select(ToDto).ToArray();
    }

    public async Task DeleteAsync(Guid userId, Guid credentialId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Deleting a repository credential is refused.");
        var credential = await db.RepositoryCredentials
            .FirstOrDefaultAsync(c => c.Id == credentialId, cancellationToken)
            ?? throw new RepositoryCredentialNotFoundException(credentialId);

        var widgetRepos = await db.WidgetRepositories.Where(r => r.CredentialId == credentialId).ToListAsync(cancellationToken);
        foreach (var r in widgetRepos) r.SetCredential(null);

        var blueprintRepos = await db.BlueprintRepositories.Where(r => r.CredentialId == credentialId).ToListAsync(cancellationToken);
        foreach (var r in blueprintRepos) r.SetCredential(null);

        var resourceIndexes = await db.ResourceIndexes.Where(i => i.CredentialId == credentialId).ToListAsync(cancellationToken);
        foreach (var i in resourceIndexes) i.SetCredential(null);

        var pluginRepos = await db.PluginRepositories.Where(r => r.CredentialId == credentialId).ToListAsync(cancellationToken);
        foreach (var r in pluginRepos) r.SetCredential(null);

        db.RepositoryCredentials.Remove(credential);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "repository_credential.deleted", "RepositoryCredential", credentialId,
                new { credential.Host, credential.Label }),
            cancellationToken);
    }

    public async Task<RepositoryTokenGrant> GetTokenAsync(Guid credentialId, Uri destination, CancellationToken cancellationToken = default)
    {
        if (indexes.IsManaged
            && indexes.TryGet()?.Indexes.FirstOrDefault(i => i.CredentialId == credentialId && i.Token is not null) is { Token: { } managedToken } managed)
        {
            var managedScope = CredentialScope.Of(new Uri(managed.Url, UriKind.Absolute));
            if (!managedScope.Authorizes(destination))
                return Withheld(credentialId, managedScope, destination);
            knownSecrets.Register($"managed-index:{managed.Key}", managedToken.Value);
            return new RepositoryTokenGrant(managedToken.Value, null);
        }

        var row = await db.RepositoryCredentials
            .AsNoTracking()
            .Where(c => c.Id == credentialId)
            .Select(c => new { c.Host, c.Label, c.EncryptedToken })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
            return RepositoryTokenGrant.None;
        if (!CredentialScope.TryParse(row.Host, out var scope))
            throw new RepositoryCredentialHostInvalidException(credentialId, row.Label, row.Host);
        if (!scope.Authorizes(destination))
            return Withheld(credentialId, scope, destination);

        var decryptedToken = protector.Unprotect(row.EncryptedToken);
        knownSecrets.Register($"repository-credential:{credentialId:D}", decryptedToken);
        return new RepositoryTokenGrant(decryptedToken, null);
    }

    private static RepositoryTokenGrant Withheld(Guid credentialId, CredentialScope scope, Uri destination) =>
        new(null, new RepositoryCredentialWithholding(credentialId, scope.Authority, CredentialScope.Describe(destination)));

    private static RepositoryCredentialDto ToDto(RepositoryCredential c) =>
        new(c.Id, c.Host, c.Label, c.CreatedByUserId, c.CreatedAtUtc);
}
