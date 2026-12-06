using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Secrets;
using System.Xml.Linq;

namespace Reeve.Infrastructure.Persistence;

public sealed partial class DataProtectionKeyBootstrapper(
    ReeveDbContext dbContext,
    IKeyManager keyManager,
    IOptions<KeyManagementOptions> keyManagementOptions,
    ILogger<DataProtectionKeyBootstrapper> logger,
    DataProtectionKekContext kekContext)
{
    private static readonly TimeSpan MaxServerClockSkew = TimeSpan.FromMinutes(5);

    public async Task<bool> EnsureActiveKeyAsync(CancellationToken cancellationToken = default)
    {
        await kekContext.InitializeAsync(cancellationToken);
        var expectedKeyIds = await WrapExistingKeysAsync(cancellationToken);
        ValidateDataProtectionDecryptPath(expectedKeyIds);

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await dbContext.Database.AdvisoryXactLockAsync(
            AdvisoryLockKey.FromRaw(DataProtectionKeyAdvisoryLock.Key), cancellationToken: cancellationToken);

        var now = DateTimeOffset.UtcNow;

        var preferred = keyManager.GetAllKeys()
            .Where(key => key.ActivationDate <= now + MaxServerClockSkew)
            .OrderByDescending(key => key.ActivationDate)
            .ThenBy(key => key.KeyId)
            .FirstOrDefault();

        if (preferred is { IsRevoked: false } && preferred.ExpirationDate > now)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        var key = keyManager.CreateNewKey(now, now + keyManagementOptions.Value.NewKeyLifetime);
        LogKeyCreated(logger, key.KeyId, key.ExpirationDate,
            kekContext.IsConfigured ? "wrapped by the provider key" : "stored unwrapped in the built-in key ring");
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<HashSet<Guid>> WrapExistingKeysAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await dbContext.Database.AdvisoryXactLockAsync(
            AdvisoryLockKey.FromRaw(DataProtectionKeyAdvisoryLock.Key), cancellationToken: cancellationToken);
        var rows = await dbContext.DataProtectionKeys
            .FromSqlRaw("SELECT * FROM integration.data_protection_keys FOR UPDATE")
            .ToListAsync(cancellationToken);
        var expectedKeyIds = new HashSet<Guid>();
        var xmlRows = new List<string?>();
        foreach (var row in rows)
        {
            if (row.Xml is null) continue;
            var rewritten = DataProtectionKeyXmlRewriter.Rewrite(row.Xml, kekContext.Current, kekContext.Find);
            if (rewritten.Changed) row.Xml = rewritten.Xml;
            xmlRows.Add(rewritten.Xml);
            try
            {
                var xml = XElement.Parse(rewritten.Xml);
                if (xml.Name.LocalName == "key" && Guid.TryParse((string?)xml.Attribute("id"), out var id)) expectedKeyIds.Add(id);
            }
            catch (System.Xml.XmlException) { }
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        var oldestVersion = DataProtectionKekEnvelope.OldestReferencedVersion(xmlRows);
        if (logger.IsEnabled(LogLevel.Information))
        {
            var oldestKekVersion = oldestVersion is null ? "none" : DataProtectionKekEnvelope.DescribeVersion(oldestVersion);
            LogKeyRingRewrapped(logger, oldestKekVersion);
        }

        await transaction.CommitAsync(cancellationToken);
        return expectedKeyIds;
    }

    private void ValidateDataProtectionDecryptPath(IReadOnlySet<Guid> expectedKeyIds)
        => DataProtectionKeyRingReadability.Validate(keyManager, expectedKeyIds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Created data-protection key {KeyId}, expiring {ExpirationDate}, {Storage}.")]
    private static partial void LogKeyCreated(ILogger logger, Guid keyId, DateTimeOffset expirationDate, string storage);

    [LoggerMessage(Level = LogLevel.Information, Message = "Data-protection key ring rewrapped; oldest KEK version still referenced is {OldestKekVersion}.")]
    private static partial void LogKeyRingRewrapped(ILogger logger, string oldestKekVersion);
}
