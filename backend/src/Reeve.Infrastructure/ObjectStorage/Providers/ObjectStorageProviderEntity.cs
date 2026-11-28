namespace Reeve.Infrastructure.ObjectStorage.Providers;

internal sealed class ObjectStorageProviderEntity
{
    public string Name { get; set; } = string.Empty;

    public ObjectStorageProviderKind Kind { get; set; }

    public string Settings { get; set; } = "{}";

    public byte[]? SecretCiphertext { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }
}
