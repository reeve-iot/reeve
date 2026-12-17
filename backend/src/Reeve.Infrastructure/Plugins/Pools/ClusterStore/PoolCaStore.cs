using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public sealed class PoolCaStore(IServiceScopeFactory scopes, IDataProtectionProvider dataProtection, TimeProvider clock)
{
    public const string IntegrationKey = "poolCluster";

    public const string SettingKey = "ca";

    private const string Purpose = "Reeve.PluginPools.CertificateAuthority.v1";

    private static readonly AdvisoryLockKey CreateLock = AdvisoryLockKey.FromHashedText("reeve.pool-cluster.ca");

    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(3650);

    private readonly IDataProtector protector = dataProtection.CreateProtector(Purpose);

    public async Task<X509Certificate2> LoadOrCreateAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await database.Database.AdvisoryXactLockAsync(CreateLock, cancellationToken: cancellationToken).ConfigureAwait(false);

        var stored = await database.IntegrationSettings
            .AsNoTracking()
            .Where(setting => setting.IntegrationKey == IntegrationKey && setting.SettingKey == SettingKey)
            .Select(setting => setting.ValueJson)
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var pkcs12 = stored is null
            ? await CreateAsync(database, cancellationToken).ConfigureAwait(false)
            : Unprotect(stored);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.Exportable);
    }

    private async Task<byte[]> CreateAsync(ReeveDbContext database, CancellationToken cancellationToken)
    {
        var pkcs12 = CreateAuthority();
        var protectedText = Convert.ToBase64String(protector.Protect(pkcs12));
        database.IntegrationSettings.Add(new IntegrationSetting(
            Guid.NewGuid(), IntegrationKey, SettingKey, JsonSerializer.Serialize(protectedText), clock.GetUtcNow()));
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return pkcs12;
    }

    private byte[] Unprotect(string valueJson)
    {
        try
        {
            return protector.Unprotect(Convert.FromBase64String(JsonSerializer.Deserialize<string>(valueJson)!));
        }
        catch (CryptographicException exception)
        {
            throw PoolCaUnreadableException.From(exception);
        }
    }

    private byte[] CreateAuthority()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=reeve-pool-ca", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = clock.GetUtcNow();
        using var authority = request.CreateSelfSigned(now.AddMinutes(-5), now + Lifetime);
        return authority.Export(X509ContentType.Pkcs12);
    }
}
