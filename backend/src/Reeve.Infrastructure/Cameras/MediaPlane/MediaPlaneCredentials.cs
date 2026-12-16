using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed record MediaPlaneSecrets(string Password, string IngestSecret);

public sealed class MediaPlaneCredentialsUnreadableException(Exception inner)
    : InvalidOperationException(
        "The media plane's credentials cannot be read with this installation's data protection keys. Remove the media "
        + "plane application with its data in Integrations > Media Plane and deploy it again; Reeve then generates new ones.",
        inner);

public interface IMediaPlaneCredentials
{
    Task<MediaPlaneSecrets> EnsureAsync(CancellationToken cancellationToken);

    Task<MediaPlaneSecrets?> ReadAsync(CancellationToken cancellationToken);
}

public sealed class MediaPlaneCredentials(
    IServiceScopeFactory scopes, IDataProtectionProvider dataProtection, TimeProvider clock) : IMediaPlaneCredentials
{
    public const string IntegrationKey = "mediaPlane";

    public const string SettingKey = "credentials";

    private const string Purpose = "Reeve.MediaPlane.Credentials.v1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IDataProtector protector = dataProtection.CreateProtector(Purpose);

    public async Task<MediaPlaneSecrets> EnsureAsync(CancellationToken cancellationToken)
    {
        if (await ReadAsync(cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        var stored = new StoredSecrets(protector.Protect(Generate()), protector.Protect(Generate()));
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.IntegrationSettings.Add(new IntegrationSetting(
                Guid.NewGuid(), IntegrationKey, SettingKey, JsonSerializer.Serialize(stored, Json), clock.GetUtcNow()));
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: "23505" })
            {
            }
        }

        return await ReadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The media plane's credentials were written but cannot be read back.");
    }

    public async Task<MediaPlaneSecrets?> ReadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var json = await db.IntegrationSettings.AsNoTracking()
            .Where(setting => setting.IntegrationKey == IntegrationKey && setting.SettingKey == SettingKey)
            .Select(setting => setting.ValueJson)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        var stored = JsonSerializer.Deserialize<StoredSecrets>(json, Json)
            ?? throw new InvalidOperationException("The media plane's stored credentials are empty.");
        try
        {
            return new MediaPlaneSecrets(protector.Unprotect(stored.Password), protector.Unprotect(stored.IngestSecret));
        }
        catch (CryptographicException exception)
        {
            throw new MediaPlaneCredentialsUnreadableException(exception);
        }
    }

    private static string Generate() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private sealed record StoredSecrets(string Password, string IngestSecret);
}
