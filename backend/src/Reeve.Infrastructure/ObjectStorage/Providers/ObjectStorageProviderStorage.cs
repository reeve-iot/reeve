using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

internal static class ObjectStorageProviderStorage
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Settings(
        string? RootPath = null,
        string? Endpoint = null,
        string? Region = null,
        string? Bucket = null,
        string? AccessKey = null,
        string? Prefix = null,
        bool ForcePathStyle = false);

    public static string EncodeSettings(ObjectStorageProviderDefinition provider) => JsonSerializer.Serialize(
        provider.Kind == ObjectStorageProviderKind.Filesystem
            ? new Settings(RootPath: provider.RootPath?.Trim())
            : new Settings(
                Endpoint: NullIfBlank(provider.Endpoint),
                Region: NullIfBlank(provider.Region) ?? "us-east-1",
                Bucket: provider.Bucket?.Trim(),
                AccessKey: provider.AccessKey?.Trim(),
                Prefix: NullIfBlank(provider.Prefix),
                ForcePathStyle: provider.ForcePathStyle),
        Json);

    public static byte[]? EncryptSecret(RuntimeSettingsEncryptor encryptor, ObjectStorageProviderDefinition provider) =>
        provider.Kind == ObjectStorageProviderKind.S3 && !string.IsNullOrEmpty(provider.SecretKey)
            ? encryptor.Encrypt(System.Text.Encoding.UTF8.GetBytes(provider.SecretKey))
            : null;

    public static ObjectStorageProviderDefinition? Decode(
        ObjectStorageProviderEntity row, RuntimeSettingsEncryptor encryptor, ILogger logger)
    {
        Settings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<Settings>(row.Settings, Json);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Object storage provider '{Provider}' has unreadable settings and is skipped.", row.Name);
            return null;
        }

        if (settings is null || row.Kind == ObjectStorageProviderKind.Database)
        {
            return null;
        }

        return new ObjectStorageProviderDefinition
        {
            Name = row.Name,
            Kind = row.Kind,
            Origin = ObjectStorageProviderOrigin.Database,
            RootPath = settings.RootPath,
            Endpoint = settings.Endpoint,
            Region = settings.Region,
            Bucket = settings.Bucket,
            AccessKey = settings.AccessKey,
            Prefix = settings.Prefix,
            ForcePathStyle = settings.ForcePathStyle,
            SecretKey = DecryptSecret(row, encryptor, logger),
        };
    }

    private static string? DecryptSecret(ObjectStorageProviderEntity row, RuntimeSettingsEncryptor encryptor, ILogger logger)
    {
        if (row.SecretCiphertext is not { Length: > 0 } ciphertext)
        {
            return null;
        }

        try
        {
            return System.Text.Encoding.UTF8.GetString(encryptor.Decrypt(ciphertext));
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            logger.LogWarning(ex, "The secret of object storage provider '{Provider}' cannot be decrypted; the provider has no secret.", row.Name);
            return null;
        }
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
