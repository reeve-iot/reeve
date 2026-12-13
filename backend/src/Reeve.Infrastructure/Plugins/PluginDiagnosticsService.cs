using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginDiagnosticsService(
    ReeveDbContext dbContext,
    PluginRegistry pluginRegistry,
    IPluginInstanceManager pluginInstanceManager,
    IntegrationSettingsStore settingsStore,
    IAuthorizationService authorizationService,
    IOptions<PluginsOptions> pluginsOptions,
    IReplicaIdentity replicaIdentity,
    ILogger<PluginDiagnosticsService> logger,
    IPluginHealthView healthView,
    TimeProvider? timeProvider = null,
    Pools.IPoolHostRule? poolHostRule = null)
{
    private const string ErrorKey = "_error";

    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    public const string RedactionPlaceholder = "***REDACTED***";

    public const string AssemblyPathRedacted = "***PATH_REDACTED***";

    private const int MaxAuditEntries = 50;
    private const int MaxDeviceEvents = 10;

    private const int MaxCustomDataBytes = 1_048_576;

    private static readonly string[] SensitiveSuffixes = ["key", "token", "secret", "password"];

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public async Task<PluginDiagnosticsPayload> BuildAsync(Guid actorUserId, Guid instanceId, CancellationToken cancellationToken)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var instance = await dbContext.PluginInstances
            .AsNoTracking()
            .FirstOrDefaultAsync(pi => pi.Id == instanceId, cancellationToken)
            ?? throw new PluginInstanceNotFoundException(instanceId);

        if (PlatformOwnedPluginInstance.IsPlatformOwned(instance))
        {
            throw new PluginInstanceNotFoundException(instanceId);
        }

        var factory = pluginRegistry.Find(instance.PluginTypeId);
        var schema = factory?.ConfigurationSchema ?? Array.Empty<PluginConfigField>();
        var runningPlugin = pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId);
        var (snapshot, healthReplicaId) = await HealthSnapshotAsync(instance, cancellationToken).ConfigureAwait(false);

        var version = factory is Pools.Pooled.PooledPluginFactory
            ? pluginRegistry.FindRegistered(instance.PluginTypeId)?.Version
            : TryGetFactoryVersion(factory);

        var read = await settingsStore.GetInstanceConfigForEditAsync(instanceId, cancellationToken).ConfigureAwait(false);
        var redactedConfig = RedactConfig(read.Config, schema, instance.SensitiveFieldNamesJson, read.ProtectedFields);

        var auditEntries = await LoadAuditEntriesAsync(instanceId, cancellationToken);

        var deviceEvents = await LoadDeviceEventsAsync(instanceId, cancellationToken);

        IReadOnlyDictionary<string, object?>? pluginCustomData = null;
        if (PluginCapabilities.Of<IPluginDiagnostics>(runningPlugin) is { } diagnosticsPlugin)
        {
            pluginCustomData = await CollectPluginCustomDataAsync(diagnosticsPlugin, instanceId, cancellationToken);
        }

        DiagnosticsViewDescriptor? view = null;
        if (PluginCapabilities.Of<IPluginDiagnosticsView>(runningPlugin) is { } diagnosticsView)
        {
            view = await BuildPluginViewAsync(diagnosticsView, instanceId, cancellationToken);
        }

        var safeAssemblyPath = snapshot.AssemblyPath is not null ? AssemblyPathRedacted : null;

        var configSafeForClient = RedactInternalUrls(redactedConfig);

        return new PluginDiagnosticsPayload(
            PluginTypeId: instance.PluginTypeId,
            DisplayName: instance.DisplayName,
            Version: version,
            AssemblyPath: safeAssemblyPath,
            InstanceId: instance.Id,
            CreatedAtUtc: instance.CreatedAtUtc,
            LastStartedAtUtc: snapshot.LastStartedAtUtc,
            RestartCount: snapshot.RestartCount,
            CurrentHealth: snapshot.CurrentHealth.ToString(),
            FaultedReason: snapshot.FaultedReason,
            ConfigRedacted: configSafeForClient,
            LastAuditEntries: auditEntries,
            LastDeviceEvents: deviceEvents,
            PluginCustomData: pluginCustomData,
            View: view,
            ReplicaId: replicaIdentity.ReplicaId,
            HealthReplicaId: healthReplicaId);
    }

    private async Task<(PluginRuntimeHealthSnapshot Snapshot, string? HealthReplicaId)> HealthSnapshotAsync(
        PluginInstance instance, CancellationToken cancellationToken)
    {
        var local = pluginInstanceManager.GetHealthSnapshot(instance.Id);
        if (pluginInstanceManager.IsInstanceRunning(instance.Id) || !PoolIsHostedElsewhere(instance.PluginTypeId))
        {
            return (local, null);
        }

        var composed = await healthView.ReadAsync([instance], cancellationToken).ConfigureAwait(false);
        return composed.TryGetValue(instance.Id, out var health)
            ? (local with
            {
                CurrentHealth = health.Status,
                HealthMessage = health.Message,
                FaultedReason = health.Status == PluginHealthStatus.Faulted ? health.Message : null,
                PluginTypeId = instance.PluginTypeId,
            }, health.ReplicaId)
            : (local, null);
    }

    private bool PoolIsHostedElsewhere(string pluginTypeId) =>
        poolHostRule is not null
        && pluginRegistry.Find(pluginTypeId) is Pools.Pooled.PooledPluginFactory pooled
        && pooled.AssignedPool is { } assignedPool
        && poolHostRule.Holds(assignedPool);

    private async Task<DiagnosticsViewDescriptor?> BuildPluginViewAsync(
        IPluginDiagnosticsView plugin,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = pluginsOptions.Value.Diagnostics.CollectTimeoutSeconds;
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), time);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            var buildTask = plugin.BuildViewAsync(linkedCts.Token);
            var delayTask = Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), time, cancellationToken);
            var winner = await Task.WhenAny(buildTask, delayTask);
            if (winner == delayTask)
            {
                logger.LogWarning(
                    "Plugin instance {InstanceId}: IPluginDiagnosticsView.BuildViewAsync exceeded the {Timeout}s budget; dropping view.",
                    instanceId, timeoutSeconds);
                return null;
            }
            return await buildTask;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin instance {InstanceId}: IPluginDiagnosticsView.BuildViewAsync threw; dropping view.", instanceId);
            return null;
        }
    }

    private async Task<IReadOnlyDictionary<string, object?>> CollectPluginCustomDataAsync(
        IPluginDiagnostics diagnosticsPlugin,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = pluginsOptions.Value.Diagnostics.CollectTimeoutSeconds;
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), time);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var sw = System.Diagnostics.Stopwatch.StartNew();

        IReadOnlyDictionary<string, object?> collected;
        try
        {
            var collectTask = diagnosticsPlugin.CollectAsync(linkedCts.Token);
            var delayTask = Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), time, cancellationToken);

            var winner = await Task.WhenAny(collectTask, delayTask);
            sw.Stop();

            if (winner == delayTask)
            {
                logger.LogWarning(
                    "Plugin instance {InstanceId}: IPluginDiagnostics.CollectAsync exceeded the {TimeoutSeconds}s budget (elapsed: {ElapsedMs}ms). Returning timeout envelope.",
                    instanceId, timeoutSeconds, sw.ElapsedMilliseconds);
                return new Dictionary<string, object?> { [ErrorKey] = "timeout" };
            }

            collected = await collectTask;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            logger.LogWarning(
                "Plugin instance {InstanceId}: IPluginDiagnostics.CollectAsync exceeded the {TimeoutSeconds}s budget via cooperative cancellation (elapsed: {ElapsedMs}ms). Returning timeout envelope.",
                instanceId, timeoutSeconds, sw.ElapsedMilliseconds);
            return new Dictionary<string, object?> { [ErrorKey] = "timeout" };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (PooledPluginCallException ex) when (ex.Code == PoolCallCodes.ResponseTooLarge)
        {
            sw.Stop();
            logger.LogWarning(
                "Plugin instance {InstanceId}: the pool's pluginCustomData answer does not fit into a frame. Returning too_large envelope.",
                instanceId);
            return new Dictionary<string, object?> { [ErrorKey] = "too_large" };
        }
        catch (Exception ex)
        {
            sw.Stop();
            var truncatedMessage = ex.Message.Length > 200 ? ex.Message[..200] : ex.Message;
            logger.LogWarning(
                ex,
                "Plugin instance {InstanceId}: IPluginDiagnostics.CollectAsync threw {ExceptionType}. Returning error envelope.",
                instanceId, ex.GetType().Name);
            return new Dictionary<string, object?>
            {
                [ErrorKey] = ex is PooledPluginCallException { Code: var code } && Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolForwardCodes.RanNothing(code) ? code : ex.GetType().Name,
                ["_message"] = truncatedMessage
            };
        }

        collected = RedactCustomData(collected);

        var serialised = JsonSerializer.Serialize(collected, SerializerOptions);
        var sizeBytes = System.Text.Encoding.UTF8.GetByteCount(serialised);
        if (sizeBytes > MaxCustomDataBytes)
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: pluginCustomData payload is {SizeBytes} bytes, exceeding the {Cap} byte cap. Returning too_large envelope.",
                instanceId, sizeBytes, MaxCustomDataBytes);
            return new Dictionary<string, object?>
            {
                [ErrorKey] = "too_large",
                ["sizeBytes"] = sizeBytes
            };
        }

        return collected;
    }

    public static IReadOnlyDictionary<string, object?> RedactCustomData(IReadOnlyDictionary<string, object?> data)
    {
        var result = new Dictionary<string, object?>(data.Count, StringComparer.Ordinal);
        foreach (var (key, value) in data)
        {
            result[key] = IsSensitiveKey(key) ? RedactionPlaceholder : RedactCustomValue(value);
        }
        return result;
    }

    private static object? RedactCustomValue(object? value)
    {
        return value switch
        {
            IReadOnlyDictionary<string, object?> dict => RedactCustomData(dict),
            IDictionary<string, object?> dict => RedactCustomData(new Dictionary<string, object?>(dict)),
            System.Collections.IEnumerable enumerable when value is not string =>
                RedactCustomArray(enumerable),
            _ => value
        };
    }

    private static List<object?> RedactCustomArray(System.Collections.IEnumerable enumerable)
    {
        var list = new List<object?>();
        foreach (var item in enumerable)
        {
            list.Add(RedactCustomValue(item));
        }
        return list;
    }

    private static bool IsSensitiveKey(string key)
    {
        foreach (var suffix in SensitiveSuffixes)
        {
            if (key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static IReadOnlyDictionary<string, JsonNode?> RedactConfig(
        IReadOnlyDictionary<string, string> config,
        IReadOnlyCollection<PluginConfigField> schema,
        string? instanceSensitiveFieldNamesJson,
        IReadOnlySet<string> protectedFields)
    {
        var sensitive = PluginSensitiveFields.Union(schema, instanceSensitiveFieldNamesJson);
        sensitive.UnionWith(protectedFields);
        var result = new Dictionary<string, JsonNode?>(capacity: config.Count, comparer: StringComparer.Ordinal);

        foreach (var pair in config)
        {
            JsonNode? value;
            if (sensitive.Contains(pair.Key))
            {
                value = JsonValue.Create(RedactionPlaceholder);
            }
            else
            {
                var parsed = TryParseJson(pair.Value);
                if (parsed is null)
                {
                    value = JsonValue.Create(pair.Value);
                }
                else
                {
                    RedactInPlace(parsed, sensitive);
                    value = parsed;
                }
            }
            result[pair.Key] = value;
        }

        return result;
    }

    public static void RedactInPlace(JsonNode node, HashSet<string> sensitiveFieldNames)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(sensitiveFieldNames);

        switch (node)
        {
            case JsonObject obj:
                RedactObject(obj, sensitiveFieldNames);
                break;
            case JsonArray arr:
                RedactArray(arr, sensitiveFieldNames);
                break;
            default:
                break;
        }
    }

    private static void RedactObject(JsonObject obj, HashSet<string> sensitiveFieldNames)
    {
        foreach (var key in obj.Select(kvp => kvp.Key).ToList())
        {
            if (sensitiveFieldNames.Contains(key))
            {
                obj[key] = JsonValue.Create(RedactionPlaceholder);
                continue;
            }

            var child = obj[key];
            if (child is JsonObject || child is JsonArray)
            {
                RedactInPlace(child, sensitiveFieldNames);
            }
        }
    }

    private static void RedactArray(JsonArray arr, HashSet<string> sensitiveFieldNames)
    {
        for (var i = 0; i < arr.Count; i++)
        {
            var element = arr[i];
            if (element is JsonObject || element is JsonArray)
            {
                RedactInPlace(element, sensitiveFieldNames);
            }
        }
    }

    public static IReadOnlyDictionary<string, JsonNode?> RedactInternalUrls(IReadOnlyDictionary<string, JsonNode?> config)
    {
        var result = new Dictionary<string, JsonNode?>(capacity: config.Count, comparer: StringComparer.Ordinal);
        foreach (var (key, node) in config)
        {
            if (node is JsonValue jsonValue &&
                jsonValue.TryGetValue<string>(out var strVal) &&
                IsInternalUrl(strVal))
            {
                result[key] = JsonValue.Create(RedactionPlaceholder);
            }
            else
            {
                result[key] = node;
            }
        }
        return result;
    }

    internal static bool IsInternalUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;

        var host = uri.Host;
        if (string.IsNullOrEmpty(host)) return false;

        if (!host.Contains('.')) return true;

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;

        if (System.Net.IPAddress.TryParse(host, out var ip))
        {
            if (System.Net.IPAddress.IsLoopback(ip)) return true;

            return IsPrivateIPv4(ip.GetAddressBytes());
        }

        return false;
    }

    private static bool IsPrivateIPv4(byte[] bytes)
    {
        if (bytes.Length != 4) return false;
        if (bytes[0] == 10) return true;
        if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
        if (bytes[0] == 192 && bytes[1] == 168) return true;
        return bytes[0] == 169 && bytes[1] == 254;
    }

    private static JsonNode? TryParseJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.AsSpan().TrimStart();
        if (trimmed.IsEmpty || (trimmed[0] != '{' && trimmed[0] != '['))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(raw);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<PluginDiagnosticsAuditEntry>> LoadAuditEntriesAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var idMarker = instanceId.ToString();

        var rows = await dbContext.AuditEntries
            .AsNoTracking()
            .Where(e => e.Scope == "PluginInstance" && e.Description.Contains(idMarker))
            .OrderByDescending(e => e.CreatedAtUtc)
            .Take(MaxAuditEntries)
            .Select(e => new
            {
                e.CreatedAtUtc,
                e.EventType,
                e.UserId,
                e.MetadataJson,
                e.Description,
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(e => new PluginDiagnosticsAuditEntry(
                TimestampUtc: e.CreatedAtUtc,
                EventType: e.EventType,
                UserId: e.UserId,
                Description: e.Description,
                Details: TryParseJsonNode(e.MetadataJson)))
            .ToArray();
    }

    private async Task<IReadOnlyList<PluginDiagnosticsDeviceEvent>> LoadDeviceEventsAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var logicalDeviceIds = await dbContext.LogicalDevices
            .AsNoTracking()
            .Where(d => d.Sources.Any(s => s.PluginInstanceId == instanceId))
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);

        if (logicalDeviceIds.Count == 0)
        {
            return Array.Empty<PluginDiagnosticsDeviceEvent>();
        }

        var events = await dbContext.DeviceStateEvents
            .AsNoTracking()
            .Where(e => logicalDeviceIds.Contains(e.LogicalDeviceId))
            .OrderByDescending(e => e.OccurredAtUtc)
            .Take(MaxDeviceEvents)
            .Select(e => new PluginDiagnosticsDeviceEvent(
                e.OccurredAtUtc,
                e.LogicalDeviceId,
                e.StateProperty,
                e.PreviousValue,
                e.NewValue,
                e.EventSource))
            .ToListAsync(cancellationToken);

        return events;
    }

    private static JsonNode? TryParseJsonNode(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryGetFactoryVersion(IPluginFactory? factory)
    {
        if (factory is null) return null;
        var asm = factory.GetType().Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info)) return info;
        var ver = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        if (!string.IsNullOrWhiteSpace(ver)) return ver;
        return asm.GetName().Version?.ToString();
    }

    internal static JsonSerializerOptions JsonOptions => SerializerOptions;
}

public sealed record PluginDiagnosticsPayload(
    string PluginTypeId,
    string DisplayName,
    string? Version,
    string? AssemblyPath,
    Guid InstanceId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? LastStartedAtUtc,
    int RestartCount,
    string CurrentHealth,
    string? FaultedReason,
    IReadOnlyDictionary<string, JsonNode?> ConfigRedacted,
    IReadOnlyList<PluginDiagnosticsAuditEntry> LastAuditEntries,
    IReadOnlyList<PluginDiagnosticsDeviceEvent> LastDeviceEvents,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, object?>? PluginCustomData,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DiagnosticsViewDescriptor? View,
    string ReplicaId,
    string? HealthReplicaId = null);

public sealed record PluginDiagnosticsAuditEntry(
    DateTimeOffset TimestampUtc,
    string EventType,
    Guid? UserId,
    string Description,
    JsonNode? Details);

public sealed record PluginDiagnosticsDeviceEvent(
    DateTimeOffset TimestampUtc,
    Guid LogicalDeviceId,
    string StateProperty,
    string? PreviousValue,
    string? NewValue,
    string EventSource);
