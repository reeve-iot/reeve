using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Observability;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.OAuth;

public sealed class PluginOAuthClientTokenStore : IPluginOAuthClientTokenStore
{
    public const string DataProtectorPurpose = "Reeve.Plugins.OAuthClient.Tokens";

    private readonly IServiceScopeFactory scopeFactory;
    private readonly IDataProtector dataProtector;
    private readonly IKnownSecretRegistry knownSecrets;

    public PluginOAuthClientTokenStore(IServiceScopeFactory scopeFactory, IDataProtectionProvider dataProtectionProvider, IKnownSecretRegistry knownSecrets)
    {
        this.scopeFactory = scopeFactory;
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        dataProtector = dataProtectionProvider.CreateProtector(DataProtectorPurpose);
        this.knownSecrets = knownSecrets;
    }

    public async Task SaveAsync(Guid pluginInstanceId, OAuthClientTokenSet tokens, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await WriteAsync(db, pluginInstanceId, tokens, cancellationToken);
    }

    internal async Task WriteAsync(ReeveDbContext db, Guid pluginInstanceId, OAuthClientTokenSet tokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        knownSecrets.Register($"plugin-oauth:{pluginInstanceId:D}:access", tokens.AccessToken);
        knownSecrets.Register($"plugin-oauth:{pluginInstanceId:D}:refresh", tokens.RefreshToken);
        var encryptedAccess = dataProtector.Protect(tokens.AccessToken);
        var encryptedRefresh = tokens.RefreshToken is null ? null : dataProtector.Protect(tokens.RefreshToken);
        var now = DateTimeOffset.UtcNow;
        var existing = await db.OAuthClientTokens.FirstOrDefaultAsync(t => t.PluginInstanceId == pluginInstanceId, cancellationToken);
        if (existing is null)
        {
            db.OAuthClientTokens.Add(new OAuthClientTokenRecord(
                pluginInstanceId,
                encryptedAccess,
                encryptedRefresh,
                tokens.ExpiresAt,
                tokens.ScopeSpaceSeparated,
                now));
        }
        else
        {
            existing.Update(encryptedAccess, encryptedRefresh, tokens.ExpiresAt, tokens.ScopeSpaceSeparated, now);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<OAuthClientTokenSet?> GetAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var record = await db.OAuthClientTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.PluginInstanceId == pluginInstanceId, cancellationToken);
        return record is null ? null : Decrypt(record);
    }

    public async Task DeleteAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.OAuthClientTokens
            .Where(t => t.PluginInstanceId == pluginInstanceId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async IAsyncEnumerable<(Guid PluginInstanceId, OAuthClientTokenSet Tokens)> ListAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await foreach (var record in db.OAuthClientTokens.AsNoTracking().AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            yield return (record.PluginInstanceId, Decrypt(record));
        }
    }

    internal OAuthClientTokenSet Decrypt(OAuthClientTokenRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var access = dataProtector.Unprotect(record.AccessTokenEncrypted);
        var refresh = record.RefreshTokenEncrypted is null ? null : dataProtector.Unprotect(record.RefreshTokenEncrypted);
        knownSecrets.Register($"plugin-oauth:{record.PluginInstanceId:D}:access", access);
        knownSecrets.Register($"plugin-oauth:{record.PluginInstanceId:D}:refresh", refresh);
        return new OAuthClientTokenSet(access, refresh, record.ExpiresAt, record.ScopeSpaceSeparated);
    }

    internal string Encrypt(string token) => dataProtector.Protect(token);
}
