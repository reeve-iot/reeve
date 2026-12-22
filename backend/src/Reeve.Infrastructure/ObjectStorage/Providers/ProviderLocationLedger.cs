using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

internal sealed record ProviderLocation(
    string Kind, string RootPath, string Endpoint, string Bucket, string Prefix, bool ForcePathStyle)
{
    public static ProviderLocation Of(ObjectStorageProviderDefinition provider) => new(
        provider.Kind.ToString(),
        (provider.RootPath ?? string.Empty).Trim(),
        (provider.Endpoint ?? string.Empty).Trim(),
        (provider.Bucket ?? string.Empty).Trim(),
        (provider.Prefix ?? string.Empty).Trim(),
        provider.ForcePathStyle);

    public ObjectStorageProviderDefinition? ToDefinition(string name) =>
        Enum.TryParse<ObjectStorageProviderKind>(Kind, out var kind) && kind != ObjectStorageProviderKind.Database
            ? new ObjectStorageProviderDefinition
            {
                Name = name,
                Kind = kind,
                Origin = ObjectStorageProviderOrigin.Managed,
                RootPath = RootPath,
                Endpoint = Endpoint,
                Bucket = Bucket,
                Prefix = Prefix,
                ForcePathStyle = ForcePathStyle,
            }
            : null;
}

internal static class ProviderLocationLedger
{
    internal const string Key = "provider_locations";

    internal const string CorruptCode = "storage_provider_location_record_corrupt";

    private const string CorruptDetail =
        "The recorded locations of the object storage providers (runtime_settings, category object_storage, key provider_locations) " +
        "cannot be read. Check where each provider's data is, then delete the row so that the next start records the declared locations.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyDictionary<string, ProviderLocation> Empty { get; } = new Dictionary<string, ProviderLocation>();

    public static IReadOnlySet<string> Locked(ProviderRuleContext context)
    {
        var names = new HashSet<string>(StringComparer.Ordinal) { context.ActiveProvider };
        if (context.RunningMigration is { } running)
        {
            names.Add(running.Source);
            names.Add(running.Target);
        }

        if (context.AwaitingPurge is { } done) names.Add(done.Source);
        names.Remove(ObjectStorageProviderNames.Database);
        return names;
    }

    public static IReadOnlyDictionary<string, ProviderLocation> Reconciled(
        ProviderRuleContext context,
        IReadOnlyDictionary<string, ProviderLocation> recorded,
        Func<string, ObjectStorageProviderDefinition?> declared)
    {
        var result = new Dictionary<string, ProviderLocation>(StringComparer.Ordinal);
        foreach (var name in Locked(context))
        {
            if (recorded.TryGetValue(name, out var location)) result[name] = location;
            else if (declared(name) is { } definition) result[name] = ProviderLocation.Of(definition);
        }

        return result;
    }

    public static async Task<IReadOnlyDictionary<string, ProviderLocation>> ReadAsync(ReeveDbContext db, CancellationToken ct)
    {
        var raw = await db.RuntimeSettings
            .AsNoTracking()
            .Where(r => r.Category == ObjectStorageStateCache.RuntimeSettingsCategory && r.Key == Key)
            .Select(r => r.Value)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw)) return Empty;
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, ProviderLocation>>(raw, Json);
            if (parsed is null || parsed.Any(pair => pair.Value?.ToDefinition(pair.Key) is null))
            {
                throw new StorageProviderRefusedException(CorruptCode, CorruptDetail);
            }

            return new Dictionary<string, ProviderLocation>(parsed, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            throw new StorageProviderRefusedException(CorruptCode, CorruptDetail);
        }
    }

    public static async Task WriteIfChangedAsync(
        ReeveDbContext db,
        IReadOnlyDictionary<string, ProviderLocation> recorded,
        IReadOnlyDictionary<string, ProviderLocation> planned,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (recorded.Count == planned.Count && planned.All(pair => recorded.TryGetValue(pair.Key, out var value) && value == pair.Value))
            return;
        var ordered = planned.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value);
        await UpsertAsync(db, Key, JsonSerializer.Serialize(ordered, Json), now, ct).ConfigureAwait(false);
    }

    public static async Task UpsertAsync(ReeveDbContext db, string key, string jsonValue, DateTimeOffset now, CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO core.runtime_settings (category, key, value, sensitive, updated_utc, updated_by)
            VALUES ({ObjectStorageStateCache.RuntimeSettingsCategory}, {key}, {jsonValue}::jsonb, false, {now}, NULL)
            ON CONFLICT (category, key) DO UPDATE
            SET value       = EXCLUDED.value,
                sensitive   = EXCLUDED.sensitive,
                updated_utc = EXCLUDED.updated_utc,
                updated_by  = EXCLUDED.updated_by
            """,
            ct).ConfigureAwait(false);

    public static async Task<IReadOnlyList<string>> CheckAsync(
        ReeveDbContext db,
        IReadOnlyList<ObjectStorageProviderDefinition> previous,
        ObjectStorageConfig declared,
        bool checkPresence,
        bool mayRecord,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var context = await ProviderRuleContextReader.ReadAsync(db, previous, ct).ConfigureAwait(false);
        IReadOnlyDictionary<string, ProviderLocation> recorded;
        try
        {
            recorded = await ReadAsync(db, ct).ConfigureAwait(false);
        }
        catch (StorageProviderRefusedException corrupt) when (corrupt.Code == CorruptCode)
        {
            return [$"{corrupt.Code}: {corrupt.Message}"];
        }

        var refusals = ManagedObjectStorage.LocationRefusals(context, recorded, declared);
        if (checkPresence) refusals = [.. refusals, .. ManagedObjectStorage.PresenceRefusals(context, declared)];
        if (refusals.Count == 0 && mayRecord)
            await WriteIfChangedAsync(db, recorded, Reconciled(context, recorded, declared.Find), now, ct).ConfigureAwait(false);
        return refusals;
    }
}
