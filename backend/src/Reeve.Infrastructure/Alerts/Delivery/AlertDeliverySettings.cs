using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.Alerts.Delivery;

public sealed record AlertDeliverySettings(IssueSeverity MinSeverity, IReadOnlyList<Guid> SinkInstanceIds)
{
    internal const string Category = "alerts";
    internal const string Key = "delivery";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static AlertDeliverySettings Default { get; } = new(IssueSeverity.Error, Array.Empty<Guid>());

    public static AlertDeliverySettings Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var settings = JsonSerializer.Deserialize<AlertDeliverySettings>(json, JsonOptions)
            ?? throw new FormatException("Alert delivery settings must be a JSON object.");
        settings.Validate();
        return settings;
    }

    public bool IsValid()
    {
        try
        {
            Validate();
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public void Validate()
    {
        if (MinSeverity is not (IssueSeverity.Warning or IssueSeverity.Error or IssueSeverity.Critical))
        {
            throw new ArgumentOutOfRangeException(nameof(MinSeverity), "Delivery severity must be Warning, Error or Critical.");
        }

        if (SinkInstanceIds is null || SinkInstanceIds.Count > 20 || SinkInstanceIds.Any(id => id == Guid.Empty) ||
            SinkInstanceIds.Distinct().Count() != SinkInstanceIds.Count)
        {
            throw new ArgumentException("Sink instances must be non-empty, unique ids, with at most 20 selections.", nameof(SinkInstanceIds));
        }
    }

    public static bool TryParseSeverity(string? value, out IssueSeverity severity)
    {
        severity = default;
        return value is { Length: > 0 } && value.All(char.IsLetter) && Enum.TryParse(value, true, out severity) &&
               severity is IssueSeverity.Warning or IssueSeverity.Error or IssueSeverity.Critical;
    }

    public static async Task<AlertDeliverySettings> ReadAsync(ReeveDbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var json = await db.RuntimeSettings.AsNoTracking().Where(x => x.Category == Category && x.Key == Key)
            .Select(x => x.Value).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (json is null) return Default;
        try { return Parse(json); }
        catch (Exception exception) when (exception is JsonException or ArgumentException or FormatException) { return Default; }
    }

    public async Task WriteAsync(IRuntimeSettingsStore store, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        Validate();
        await store.SetAsync(Category, Key, this, ct: ct).ConfigureAwait(false);
    }
}
