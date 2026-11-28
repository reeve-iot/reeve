using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Serialization;

namespace Reeve.Domain.Entities;

public sealed record BackupCodeEntry(
    [property: JsonPropertyName("hash")] string Hash,
    [property: JsonPropertyName("salt")] string Salt);

public sealed class UserBackupCodeSet
{
    private static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptionsDefaults.CanonicalWire;

    private UserBackupCodeSet()
    {
    }

    private UserBackupCodeSet(Guid id, Guid userId, string codesJson, DateTimeOffset generatedAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Backup code set id is required.", nameof(id)) : id;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        CodesJson = codesJson ?? throw new ArgumentNullException(nameof(codesJson));
        GeneratedAtUtc = generatedAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public string CodesJson { get; private set; } = null!;

    public DateTimeOffset GeneratedAtUtc { get; private set; }

    public static UserBackupCodeSet Create(
        Guid id,
        Guid userId,
        IReadOnlyList<BackupCodeEntry> codes,
        DateTimeOffset generatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(codes);
        return new UserBackupCodeSet(id, userId, JsonSerializer.Serialize(codes, JsonOptions), generatedAtUtc);
    }

    public bool Consume(string hashToRemove)
    {
        var codes = GetCodes();
        var updated = codes.Where(c => !string.Equals(c.Hash, hashToRemove, StringComparison.Ordinal)).ToList();
        if (updated.Count == codes.Count)
        {
            return false;
        }

        CodesJson = JsonSerializer.Serialize(updated, JsonOptions);
        return true;
    }

    public IReadOnlyList<BackupCodeEntry> GetCodes()
    {
        return JsonSerializer.Deserialize<List<BackupCodeEntry>>(CodesJson, JsonOptions) ?? [];
    }

    public int RemainingCount => GetCodes().Count;
}
