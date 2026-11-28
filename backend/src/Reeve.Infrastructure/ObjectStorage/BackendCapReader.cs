using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class BackendCapReader
{
    internal const string RuntimeSettingsCategory = "object_storage";

    internal const string BackendCapsKey = "backend_caps";

    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ILogger<BackendCapReader>? _logger;
    private readonly ConcurrentDictionary<string, long> _defaults;
    private readonly object _gate = new();
    private volatile Snapshot? _snapshot;

    public BackendCapReader(IServiceScopeFactory scopeFactory, ILogger<BackendCapReader> logger)
        : this(scopeFactory, logger, defaults: BuildDefaults())
    {
    }

    internal BackendCapReader(IServiceScopeFactory? scopeFactory, ILogger<BackendCapReader>? logger, IDictionary<string, long> defaults)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _defaults = new ConcurrentDictionary<string, long>(defaults, StringComparer.Ordinal);
    }

    public long GetCap(string backendName, long? fallback = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(backendName);

        var snapshot = _snapshot;
        if (snapshot is null)
        {
            snapshot = LoadSnapshot();
        }

        if (snapshot.Caps.TryGetValue(backendName, out var value))
        {
            return value;
        }

        return _defaults.TryGetValue(backendName, out var known)
            ? known
            : fallback ?? ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes;
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _snapshot = null;
        }
    }

    private Snapshot LoadSnapshot()
    {
        lock (_gate)
        {
            if (_snapshot is not null)
            {
                return _snapshot;
            }

            var caps = new Dictionary<string, long>(_defaults, StringComparer.Ordinal);
            if (_scopeFactory is not null)
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                var raw = db.RuntimeSettings
                    .AsNoTracking()
                    .Where(r => r.Category == RuntimeSettingsCategory && r.Key == BackendCapsKey)
                    .Select(r => r.Value)
                    .FirstOrDefault();

                if (!string.IsNullOrEmpty(raw))
                {
                    try
                    {
                        ParseOverrides(raw, caps);
                    }
                    catch (JsonException ex)
                    {
                        _logger?.LogWarning(ex, "BackendCapReader: malformed runtime_settings backend_caps blob; using defaults.");
                    }
                }
            }

            var snapshot = new Snapshot(caps);
            _snapshot = snapshot;
            return snapshot;
        }
    }

    private static void ParseOverrides(string raw, IDictionary<string, long> caps)
    {
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out var v) && v > 0)
            {
                caps[prop.Name] = v;
            }
        }
    }

    private static Dictionary<string, long> BuildDefaults() => new(StringComparer.Ordinal)
    {
        ["db"] = ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes,
        ["fs"] = ObjectStorageLimitDefaults.DefaultFsMaxObjectSizeBytes,
        ["s3"] = ObjectStorageLimitDefaults.DefaultS3MaxObjectSizeBytes,
    };

    private sealed record Snapshot(IReadOnlyDictionary<string, long> Caps);

    internal static BackendCapReader CreateForTests(IDictionary<string, long>? overrides = null)
    {
        var defaults = BuildDefaults();
        if (overrides is not null)
        {
            foreach (var kvp in overrides)
            {
                defaults[kvp.Key] = kvp.Value;
            }
        }
        return new BackendCapReader(scopeFactory: null, logger: null, defaults);
    }
}
