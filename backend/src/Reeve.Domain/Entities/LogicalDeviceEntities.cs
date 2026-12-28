using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using Reeve.Contracts;
using Reeve.Domain.Serialization;

namespace Reeve.Domain.Entities;

public enum SourceHealth
{
    Online = 0,
    Degraded = 1,
    Offline = 2
}

public enum FailoverPolicy
{
    PreferPrimary = 0,
    Sticky = 1
}

public enum BasicTileVisibility
{
    Auto = 0,
    Shown = 1,
    Hidden = 2
}

public enum BasicTilePresentation
{
    Auto = 0,
    Light = 1,
    Outlet = 2
}

public sealed record BasicTilePreferences
{
    public BasicTilePreferences(string quickAction = "auto", IReadOnlyList<string>? stateLine = null, BasicTileVisibility visibility = BasicTileVisibility.Auto,
        BasicTilePresentation presentsAs = BasicTilePresentation.Auto)
    {
        if (quickAction is not ("auto" or "none") && string.IsNullOrWhiteSpace(quickAction))
            throw new ArgumentException("Quick action must be auto, none, or a capability key.", nameof(quickAction));
        if (!Enum.IsDefined(visibility)) throw new ArgumentException("Visibility is invalid.", nameof(visibility));
        if (!Enum.IsDefined(presentsAs)) throw new ArgumentException("Presents-as is invalid.", nameof(presentsAs));
        var keys = stateLine?.Select(key => key?.Trim() ?? string.Empty).ToArray();
        if (keys is not null && keys.Any(key => key.Length == 0))
            throw new ArgumentException("State line keys are required.", nameof(stateLine));
        if (keys is { Length: > 2 }) throw new ArgumentException("State line supports at most two capability keys.", nameof(stateLine));
        if (keys is { Length: 0 }) throw new ArgumentException("State line requires one or two capability keys.", nameof(stateLine));
        if (keys is not null && keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
            throw new ArgumentException("State line keys must be unique.", nameof(stateLine));
        QuickAction = quickAction is "auto" or "none" ? quickAction : quickAction.Trim();
        StateLine = keys;
        Visibility = visibility;
        PresentsAs = presentsAs;
    }

    public string QuickAction { get; }
    public IReadOnlyList<string>? StateLine { get; }
    public BasicTileVisibility Visibility { get; }
    public BasicTilePresentation PresentsAs { get; }

    [JsonIgnore]
    public bool IsAuto => QuickAction == "auto" && StateLine is null && Visibility == BasicTileVisibility.Auto
        && PresentsAs == BasicTilePresentation.Auto;
}

public sealed record DeviceCapabilityDto(string CapabilityKey, string DisplayName, bool IsControllable);

public class SourceNotFoundDomainException(string message = "Source not found.") : DomainException(message);
public class OnlySourceCannotBeDetachedDomainException(string message = "Cannot detach the only source from a logical device.") : DomainException(message);
public class SourceAlreadyExistsDomainException(string message = "Source already exists in this logical device.") : DomainException(message);
public class MismatchedDeviceTypeDomainException(string message) : DomainException(message);
public class InvalidLogicalDeviceOperationDomainException(string message) : DomainException(message);

public sealed class DeviceSource : IFailoverCandidate
{
    private readonly List<DeviceCapabilityDto> capabilities = [];

    private DeviceSource() { }

    public DeviceSource(Guid pluginInstanceId, string externalId, string deviceType, string? firmwareVersion, DateTimeOffset createdAtUtc)
    {
        Id = Guid.NewGuid();
        PluginInstanceId = pluginInstanceId == Guid.Empty ? throw new ArgumentException("Plugin instance id is required.", nameof(pluginInstanceId)) : pluginInstanceId;
        ExternalId = NormalizeRequired(externalId, nameof(externalId));
        DeviceType = NormalizeRequired(deviceType, nameof(deviceType));
        FirmwareVersion = firmwareVersion;
        Health = SourceHealth.Online;
        LastSeenAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid? LogicalDeviceId { get; private set; }

    public Guid PluginInstanceId { get; private set; }

    public string ExternalId { get; private set; } = null!;

    public string DeviceType { get; private set; } = null!;

    public string? FirmwareVersion { get; private set; }

    public SourceHealth Health { get; private set; }

    public bool OfflineByHost { get; private set; }

    public DateTimeOffset LastSeenAtUtc { get; private set; }

    public int Priority { get; private set; }

    public string? ReportedName { get; private set; }

    public string? FriendlyName { get; private set; }

    public string DisplayName => FriendlyName ?? ReportedName ?? ExternalId;

    public string? ChannelLabelsJson { get; private set; }

    public IReadOnlyDictionary<string, string> ChannelLabels =>
        string.IsNullOrEmpty(ChannelLabelsJson)
            ? new Dictionary<string, string>()
            : System.Text.Json.JsonSerializer.Deserialize(ChannelLabelsJson, StoredJsonContext.Default.DictionaryStringString) ?? [];

    public DeviceCurrentState? CurrentState { get; private set; }

    public IReadOnlyCollection<DeviceCapabilityDto> Capabilities => capabilities;

    internal static DeviceSource Hydrate(Guid id, Guid pluginInstanceId, string externalId, string deviceType, string? firmwareVersion, SourceHealth health, DateTimeOffset lastSeenAtUtc, int priority, IEnumerable<DeviceCapabilityDto> capabilities)
    {
        var source = new DeviceSource
        {
            Id = id,
            PluginInstanceId = pluginInstanceId,
            ExternalId = externalId,
            DeviceType = deviceType,
            FirmwareVersion = firmwareVersion,
            Health = health,
            LastSeenAtUtc = lastSeenAtUtc,
            Priority = priority
        };
        source.capabilities.AddRange(capabilities);
        return source;
    }

    internal void ShowState(
        System.Text.Json.JsonDocument? rawPayloadJson, System.Text.Json.JsonDocument? typedStateJson,
        DateTimeOffset capturedAtUtc, DateTimeOffset? sourceObservedAtUtc, long stateVersion)
    {
        CurrentState ??= new DeviceCurrentState(Id, null, capturedAtUtc, capturedAtUtc);
        CurrentState.Show(rawPayloadJson, typedStateJson, capturedAtUtc, sourceObservedAtUtc, stateVersion);
    }

    internal void UpdateHealth(SourceHealth health, DateTimeOffset lastSeenAtUtc)
    {
        Health = health;
        OfflineByHost = false;
        LastSeenAtUtc = lastSeenAtUtc;
    }

    internal void UpdateDeviceType(string deviceType)
    {
        DeviceType = NormalizeRequired(deviceType, nameof(deviceType));
    }

    internal void SetPriority(int priority)
    {
        Priority = priority;
    }

    internal void Rename(string? friendlyName)
    {
        FriendlyName = string.IsNullOrWhiteSpace(friendlyName) ? null : friendlyName.Trim();
    }

    internal void SetChannelLabel(string key, string? name)
    {
        var labels = new SortedDictionary<string, string>(ChannelLabels.ToDictionary(pair => pair.Key, pair => pair.Value), StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(name)) labels.Remove(key);
        else labels[key] = name.Trim();
        ChannelLabelsJson = labels.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(labels, StoredJsonContext.Default.SortedDictionaryStringString);
    }

    internal void RecordReportedName(string? reportedName)
    {
        ReportedName = string.IsNullOrWhiteSpace(reportedName) ? null : reportedName.Trim();
    }

    internal void RecordCapabilities(IEnumerable<DeviceCapabilityDto> newCapabilities, DateTimeOffset updatedAtUtc)
    {
        capabilities.Clear();
        capabilities.AddRange(newCapabilities);
        LastSeenAtUtc = updatedAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class LogicalDevice
{
    public const int MaxFriendlyNameLength = 200;

    private readonly List<DeviceSource> sources = [];

    private LogicalDevice() { }

    public static string DetachedName(string friendlyName)
    {
        const string suffix = " (detached)";
        return BoundedText.Cap(friendlyName, MaxFriendlyNameLength - suffix.Length) + suffix;
    }

    public LogicalDevice(Guid id, string deviceType, string friendlyName, Guid? roomId, DeviceSource primarySource, DateTimeOffset createdAtUtc, bool friendlyNameUserSet = false)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Id is required.", nameof(id)) : id;
        DeviceType = NormalizeRequired(deviceType, nameof(deviceType));
        FriendlyName = NormalizeRequired(friendlyName, nameof(friendlyName));
        RoomId = roomId;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
        FailoverPolicy = FailoverPolicy.PreferPrimary;

        ArgumentNullException.ThrowIfNull(primarySource);
        EnsureTypeCompatible(primarySource.DeviceType, deviceType);

        primarySource.SetPriority(0);
        sources.Add(primarySource);

        IsFriendlyNameUserSet = friendlyNameUserSet;
        ExcludeFromAverageTemperature = ExcludedFromAverageTemperatureByDefault(DeviceType);
    }

    private const string UnclassifiedDeviceType = "Unknown";

    private static void EnsureTypeCompatible(string sourceType, string logicalType)
    {
        if (!string.Equals(sourceType, logicalType, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(sourceType, UnclassifiedDeviceType, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(logicalType, UnclassifiedDeviceType, StringComparison.OrdinalIgnoreCase))
        {
            throw new MismatchedDeviceTypeDomainException($"Source device type '{sourceType}' does not match logical device type '{logicalType}'.");
        }
    }

    public Guid Id { get; private set; }

    public string DeviceType { get; private set; } = null!;

    public string FriendlyName { get; private set; } = null!;

    public bool IsFriendlyNameUserSet { get; private set; }

    public Guid? RoomId { get; private set; }

    public Room? Room { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public FailoverPolicy FailoverPolicy { get; private set; }

    public Guid? LastActiveSourceId { get; private set; }

    public DateTimeOffset? RetiredAtUtc { get; private set; }

    public Guid? ReplacedByDeviceId { get; private set; }

    public Guid? RehomedSourceId { get; private set; }

    public bool IsRetired => RetiredAtUtc is not null;

    public DeviceAvailability Availability
    {
        get
        {
            var activeId = ActiveSourceId;
            return ActiveSourceSelection.AvailabilityOf(
                activeId == null ? null : sources.First(s => s.Id == activeId).Health);
        }
    }

    public string SourceId => sources.FirstOrDefault(s => s.Id == ActiveSourceId)?.ExternalId ?? "unknown";

    public Guid? PluginInstanceId => sources.FirstOrDefault(s => s.Id == ActiveSourceId)?.PluginInstanceId;

    public DeviceCurrentState? CurrentState => sources.FirstOrDefault(s => s.Id == ActiveSourceId)?.CurrentState;

    public IReadOnlyCollection<DeviceSource> Sources => sources.AsReadOnly();

    public IReadOnlyCollection<DeviceCapability> Capabilities => capabilities;

    public IReadOnlyCollection<DeviceChannelLabel> ChannelLabels => channelLabels;

    public string? CriticalCapabilityKeysJson { get; private set; }

    public BasicTilePreferences? BasicTilePreferences { get; private set; }

    private readonly List<DeviceCapability> capabilities = [];
    private readonly List<DeviceChannelLabel> channelLabels = [];

    internal static LogicalDevice Hydrate(Guid id, string deviceType, string friendlyName, Guid? roomId, FailoverPolicy failoverPolicy, Guid? lastActiveSourceId, IEnumerable<DeviceSource> sources, DateTimeOffset createdAtUtc, DateTimeOffset updatedAtUtc, int? freshnessTtlSecondsOverride = null)
    {
        var sourceList = sources.ToList();
        if (sourceList.Count == 0) throw new InvalidLogicalDeviceOperationDomainException("Logical device must have at least one source.");
        if (sourceList.Any(s => s.DeviceType != deviceType)) throw new MismatchedDeviceTypeDomainException("One or more sources have a mismatched device type.");

        var device = new LogicalDevice
        {
            Id = id,
            DeviceType = deviceType,
            FriendlyName = friendlyName,
            RoomId = roomId,
            FailoverPolicy = failoverPolicy,
            LastActiveSourceId = lastActiveSourceId,
            CreatedAtUtc = createdAtUtc,
            UpdatedAtUtc = updatedAtUtc,
            FreshnessTtlSecondsOverride = freshnessTtlSecondsOverride
        };
        device.sources.AddRange(sourceList);
        return device;
    }

    public Guid? ActiveSourceId => ActiveSourceSelection.Select(sources, FailoverPolicy, LastActiveSourceId);

    public Guid? SelectActiveSource(DateTimeOffset evaluationTimeUtc)
    {
        var active = ActiveSourceId;
        if (active != LastActiveSourceId)
        {
            EnsureForwardInTime(evaluationTimeUtc);
            LastActiveSourceId = active;
            UpdatedAtUtc = evaluationTimeUtc;
        }
        return active;
    }

    public IReadOnlyCollection<DeviceCapabilityDto> ActiveCapabilities
    {
        get
        {
            var activeId = ActiveSourceId;
            if (activeId == null) return Array.Empty<DeviceCapabilityDto>();
            return sources.First(s => s.Id == activeId).Capabilities;
        }
    }

    public void Rename(string friendlyName, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        var normalized = NormalizeRequired(friendlyName, nameof(friendlyName));
        if (!string.Equals(normalized, FriendlyName, StringComparison.Ordinal))
        {
            FriendlyName = normalized;
            IsFriendlyNameUserSet = true;
        }
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetBasicTilePreferences(BasicTilePreferences? preferences, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        BasicTilePreferences = preferences?.IsAuto == true ? null : preferences;
        UpdatedAtUtc = updatedAtUtc;
    }

    public bool ExcludeFromAverageTemperature { get; private set; }

    public static bool ExcludedFromAverageTemperatureByDefault(string deviceType) =>
        string.Equals(deviceType, DeviceTypes.WaterHeater, StringComparison.OrdinalIgnoreCase);

    public void SetExcludeFromAverageTemperature(bool exclude, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        ExcludeFromAverageTemperature = exclude;
        UpdatedAtUtc = updatedAtUtc;
    }

    public int? FreshnessTtlSecondsOverride { get; private set; }

    public void SetFreshnessTtlSecondsOverride(int? seconds, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        FreshnessTtlSecondsOverride = seconds is > 0 ? seconds : null;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetCriticalCapabilityKeys(IEnumerable<string> keys)
    {
        var normalized = keys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();
        CriticalCapabilityKeysJson = normalized.Length == 0
            ? null
            : System.Text.Json.JsonSerializer.Serialize(normalized, StoredJsonContext.Default.StringArray);
    }

    public void AssignRoom(Guid? roomId, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        RoomId = roomId;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetFailoverPolicy(FailoverPolicy policy, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        if (!Enum.IsDefined(policy)) throw new ArgumentException("Invalid failover policy.", nameof(policy));
        FailoverPolicy = policy;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void AttachSource(DeviceSource source, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        if (IsRetired) throw new InvalidLogicalDeviceOperationDomainException("A retired device cannot accept sources.");
        ArgumentNullException.ThrowIfNull(source);
        EnsureTypeCompatible(source.DeviceType, DeviceType);
        if (sources.Any(s => s.PluginInstanceId == source.PluginInstanceId && s.ExternalId == source.ExternalId))
            throw new SourceAlreadyExistsDomainException("Source already exists in this logical device.");

        source.SetPriority(sources.Count);
        sources.Add(source);
        UpdatedAtUtc = updatedAtUtc;
    }

    public DeviceSource DetachSource(Guid sourceId, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        var source = sources.FirstOrDefault(s => s.Id == sourceId) ?? throw new SourceNotFoundDomainException();
        if (sources.Count <= 1) throw new OnlySourceCannotBeDetachedDomainException("Cannot detach the only source from a logical device.");
        sources.Remove(source);

        ReorderContiguously();

        if (LastActiveSourceId == sourceId) LastActiveSourceId = null;

        UpdatedAtUtc = updatedAtUtc;
        return source;
    }

    public void PromotePrimary(Guid sourceId, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        var source = sources.FirstOrDefault(s => s.Id == sourceId) ?? throw new SourceNotFoundDomainException();

        foreach (var s in sources)
        {
            if (s.Priority < source.Priority) s.SetPriority(s.Priority + 1);
        }
        source.SetPriority(0);

        sources.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        UpdatedAtUtc = updatedAtUtc;
    }

    public void ReorderPriorities(IEnumerable<Guid> orderedSourceIds, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        var idList = orderedSourceIds.ToList();
        if (idList.Count != sources.Count) throw new InvalidLogicalDeviceOperationDomainException("Must provide all source IDs for reordering.");
        if (idList.Distinct().Count() != idList.Count) throw new InvalidLogicalDeviceOperationDomainException("Duplicate IDs in reorder list.");

        for (int i = 0; i < idList.Count; i++)
        {
            var source = sources.FirstOrDefault(s => s.Id == idList[i]) ?? throw new SourceNotFoundDomainException($"Source {idList[i]} not found.");
            source.SetPriority(i);
        }

        sources.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        UpdatedAtUtc = updatedAtUtc;
    }

    public void RecordSourceHealth(Guid sourceId, SourceHealth health, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        var source = sources.FirstOrDefault(s => s.Id == sourceId) ?? throw new SourceNotFoundDomainException();
        source.UpdateHealth(health, updatedAtUtc);
        UpdatedAtUtc = updatedAtUtc;
    }

    public void RecordSourceCapabilities(Guid sourceId, IEnumerable<DeviceCapabilityDto> capabilities, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        var source = sources.FirstOrDefault(s => s.Id == sourceId) ?? throw new SourceNotFoundDomainException();
        source.RecordCapabilities(capabilities, updatedAtUtc);
        UpdatedAtUtc = updatedAtUtc;
    }

    public void RenameSource(Guid sourceId, string? friendlyName, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        var source = sources.FirstOrDefault(s => s.Id == sourceId) ?? throw new SourceNotFoundDomainException();
        source.Rename(friendlyName);
        UpdatedAtUtc = updatedAtUtc;
    }

    public void RenameSourceChannel(Guid sourceId, string channelKey, string? name, DateTimeOffset updatedAtUtc)
    {
        EnsureForwardInTime(updatedAtUtc);
        var source = sources.FirstOrDefault(s => s.Id == sourceId) ?? throw new SourceNotFoundDomainException();
        source.SetChannelLabel(channelKey, name);
        UpdatedAtUtc = updatedAtUtc;
    }

    public void RecordSourceReportedName(Guid sourceId, string? reportedName, DateTimeOffset updatedAtUtc)
    {
        var source = sources.FirstOrDefault(s => s.Id == sourceId) ?? throw new SourceNotFoundDomainException();
        var normalized = string.IsNullOrWhiteSpace(reportedName) ? null : reportedName.Trim();
        var reportedNameChanged = !string.Equals(source.ReportedName, normalized, StringComparison.Ordinal);

        var followedName = PrimaryReportedNameToFollow();
        if (!reportedNameChanged && followedName is null) return;

        EnsureForwardInTime(updatedAtUtc);
        if (reportedNameChanged) source.RecordReportedName(normalized);
        FollowPrimaryReportedName();
        UpdatedAtUtc = updatedAtUtc;
    }

    private string? PrimaryReportedNameToFollow()
    {
        if (IsFriendlyNameUserSet) return null;
        var reported = sources.MinBy(s => s.Priority)?.ReportedName;
        return reported is null || string.Equals(reported, FriendlyName, StringComparison.Ordinal) ? null : reported;
    }

    private void FollowPrimaryReportedName()
    {
        if (PrimaryReportedNameToFollow() is { } reported) FriendlyName = reported;
    }

    public void ReclassifySingleSource(Guid sourceId, string deviceType, DateTimeOffset updatedAtUtc)
    {
        var source = sources.FirstOrDefault(s => s.Id == sourceId) ?? throw new SourceNotFoundDomainException();
        var normalized = NormalizeRequired(deviceType, nameof(deviceType));
        if (!string.Equals(DeviceType, UnclassifiedDeviceType, StringComparison.OrdinalIgnoreCase)) return;
        EnsureForwardInTime(updatedAtUtc);
        if (sources.Count != 1)
        {
            throw new MismatchedDeviceTypeDomainException(
                "Cannot reclassify a multi-source logical device; all sources must share one type.");
        }
        source.UpdateDeviceType(normalized);
        DeviceType = normalized;
        if (ExcludedFromAverageTemperatureByDefault(normalized)) ExcludeFromAverageTemperature = true;
        UpdatedAtUtc = updatedAtUtc;
    }

    public static RehomeResult RehomeSource(LogicalDevice from, Guid sourceId, string newType,
        LogicalDevice? returnTarget, Guid newDeviceId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(from);
        var normalized = NormalizeRequired(newType, nameof(newType));
        from.EnsureForwardInTime(now);
        var source = from.sources.FirstOrDefault(candidate => candidate.Id == sourceId)
            ?? throw new SourceNotFoundDomainException();
        if (returnTarget is not null)
        {
            if (!returnTarget.IsRetired || !string.Equals(returnTarget.DeviceType, normalized, StringComparison.OrdinalIgnoreCase))
                throw new InvalidLogicalDeviceOperationDomainException("The return target must be retired and have the reported type.");
            returnTarget.EnsureForwardInTime(now);
        }

        from.sources.Remove(source);
        from.ReorderContiguously();
        if (from.LastActiveSourceId == sourceId) from.LastActiveSourceId = null;
        from.UpdatedAtUtc = now;
        source.UpdateDeviceType(normalized);

        LogicalDevice target;
        if (returnTarget is not null)
        {
            returnTarget.RetiredAtUtc = null;
            returnTarget.ReplacedByDeviceId = null;
            returnTarget.RehomedSourceId = null;
            returnTarget.AttachSource(source, now);
            target = returnTarget;
        }
        else
        {
            target = new LogicalDevice(newDeviceId, normalized, from.FriendlyName, from.RoomId, source, now,
                from.IsFriendlyNameUserSet);
        }

        if (from.sources.Count == 0) from.Retire(target.Id, sourceId, now);
        return new RehomeResult(from, target, source, returnTarget is null);
    }

    public DeviceSource ReleaseReplacedSource(Guid sourceId, Guid replacedByDeviceId, DateTimeOffset now)
    {
        EnsureForwardInTime(now);
        var source = sources.FirstOrDefault(candidate => candidate.Id == sourceId)
            ?? throw new SourceNotFoundDomainException();
        sources.Remove(source);
        ReorderContiguously();
        if (LastActiveSourceId == sourceId) LastActiveSourceId = null;
        UpdatedAtUtc = now;
        if (sources.Count == 0) Retire(replacedByDeviceId, sourceId, now);
        return source;
    }

    public void Retire(Guid replacedByDeviceId, Guid rehomedSourceId, DateTimeOffset retiredAtUtc)
    {
        EnsureForwardInTime(retiredAtUtc);
        if (sources.Count != 0) throw new InvalidLogicalDeviceOperationDomainException("A device with sources cannot be retired.");
        if (replacedByDeviceId == Guid.Empty || rehomedSourceId == Guid.Empty)
            throw new ArgumentException("Replacement and re-homed source ids are required.");
        RetiredAtUtc = retiredAtUtc;
        ReplacedByDeviceId = replacedByDeviceId;
        RehomedSourceId = rehomedSourceId;
        UpdatedAtUtc = retiredAtUtc;
    }

    private void ReorderContiguously()
    {
        var ordered = sources.OrderBy(s => s.Priority).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].SetPriority(i);
        }
    }

    private void EnsureForwardInTime(DateTimeOffset updatedAtUtc)
    {
        if (updatedAtUtc < UpdatedAtUtc)
        {
            throw new InvalidLogicalDeviceOperationDomainException("Time cannot move backwards.");
        }
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed record RehomeResult(LogicalDevice From, LogicalDevice Target, DeviceSource Source, bool TargetCreated);

public enum MergeMatchKind
{
    Ieee = 0,
    Mac = 1,
    Ip = 2,
    Name = 3
}

public sealed class MergeSuggestion
{
    private MergeSuggestion() { }

    public MergeSuggestion(Guid leftLogicalDeviceId, Guid rightLogicalDeviceId, MergeMatchKind matchKind, string matchValue, DateTimeOffset createdAtUtc)
    {
        if (leftLogicalDeviceId == rightLogicalDeviceId)
            throw new InvalidLogicalDeviceOperationDomainException("Cannot suggest merging a device into itself.");

        Id = Guid.NewGuid();

        var leftBytes = leftLogicalDeviceId.ToByteArray();
        var rightBytes = rightLogicalDeviceId.ToByteArray();
        bool isLeftSmaller = false;
        for (int i = 0; i < 16; i++)
        {
            if (leftBytes[i] < rightBytes[i]) { isLeftSmaller = true; break; }
            if (leftBytes[i] > rightBytes[i]) { isLeftSmaller = false; break; }
        }

        if (isLeftSmaller)
        {
            LeftLogicalDeviceId = leftLogicalDeviceId;
            RightLogicalDeviceId = rightLogicalDeviceId;
        }
        else
        {
            LeftLogicalDeviceId = rightLogicalDeviceId;
            RightLogicalDeviceId = leftLogicalDeviceId;
        }

        MatchKind = matchKind;
        MatchValue = string.IsNullOrWhiteSpace(matchValue) ? throw new ArgumentException("Match value is required.", nameof(matchValue)) : matchValue.Trim();
        CreatedAtUtc = createdAtUtc;
        Dismissed = false;
    }

    public Guid Id { get; private set; }
    public Guid LeftLogicalDeviceId { get; private set; }
    public Guid RightLogicalDeviceId { get; private set; }
    public MergeMatchKind MatchKind { get; private set; }
    public string MatchValue { get; private set; } = null!;
    public bool Dismissed { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? DismissedAtUtc { get; private set; }

    public void Dismiss(DateTimeOffset dismissedAtUtc)
    {
        if (Dismissed) return;
        Dismissed = true;
        DismissedAtUtc = dismissedAtUtc;
    }

    internal static MergeSuggestion Hydrate(Guid id, Guid leftLogicalDeviceId, Guid rightLogicalDeviceId, MergeMatchKind matchKind, string matchValue, bool dismissed, DateTimeOffset createdAtUtc, DateTimeOffset? dismissedAtUtc)
    {
        return new MergeSuggestion
        {
            Id = id,
            LeftLogicalDeviceId = leftLogicalDeviceId,
            RightLogicalDeviceId = rightLogicalDeviceId,
            MatchKind = matchKind,
            MatchValue = matchValue,
            Dismissed = dismissed,
            CreatedAtUtc = createdAtUtc,
            DismissedAtUtc = dismissedAtUtc
        };
    }
}
