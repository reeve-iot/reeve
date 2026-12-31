namespace Reeve.Domain.Entities;

public enum EgressAllowlistEntryKind
{
    Host = 0,
    PrivateHost = 1,
    IpAddress = 2
}

public sealed class EgressAllowlistEntry
{
    private EgressAllowlistEntry()
    {
    }

    public EgressAllowlistEntry(
        Guid id,
        EgressAllowlistEntryKind kind,
        string pattern,
        bool enabled,
        string? note,
        Guid? createdByUserId,
        DateTimeOffset createdAtUtc,
        DateTimeOffset updatedAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Egress allowlist entry id is required.", nameof(id)) : id;
        Kind = kind;
        Pattern = NormalizeRequired(pattern, nameof(pattern));
        Enabled = enabled;
        Note = NormalizeOptional(note);
        CreatedByUserId = createdByUserId;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = updatedAtUtc;
    }

    public Guid Id { get; private set; }

    public EgressAllowlistEntryKind Kind { get; private set; }

    public string Pattern { get; private set; } = null!;

    public bool Enabled { get; private set; }

    public string? Note { get; private set; }

    public Guid? CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void SetEnabled(bool enabled, DateTimeOffset updatedAtUtc)
    {
        Enabled = enabled;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetNote(string? note, DateTimeOffset updatedAtUtc)
    {
        Note = NormalizeOptional(note);
        UpdatedAtUtc = updatedAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName) =>
        string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Value is required.", paramName) : value.Trim();

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class BlockedEgressEvent
{
    private BlockedEgressEvent()
    {
    }

    public BlockedEgressEvent(
        Guid id,
        string host,
        int? port,
        string? scheme,
        string? resolvedIp,
        string reason,
        string subsystem,
        string? pluginTypeId,
        Guid? pluginInstanceId,
        Guid? workflowExecutionId,
        Guid? actorUserId,
        DateTimeOffset firstSeenUtc,
        DateTimeOffset lastSeenUtc,
        int occurrenceCount)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Blocked egress event id is required.", nameof(id)) : id;
        Host = NormalizeRequired(host, nameof(host));
        Port = port;
        Scheme = NormalizeOptional(scheme);
        ResolvedIp = NormalizeOptional(resolvedIp);
        Reason = NormalizeRequired(reason, nameof(reason));
        Subsystem = NormalizeRequired(subsystem, nameof(subsystem));
        PluginTypeId = NormalizeOptional(pluginTypeId);
        PluginInstanceId = pluginInstanceId;
        WorkflowExecutionId = workflowExecutionId;
        ActorUserId = actorUserId;
        FirstSeenUtc = firstSeenUtc;
        LastSeenUtc = lastSeenUtc;
        OccurrenceCount = occurrenceCount < 1 ? 1 : occurrenceCount;
    }

    public Guid Id { get; private set; }

    public string Host { get; private set; } = null!;

    public int? Port { get; private set; }

    public string? Scheme { get; private set; }

    public string? ResolvedIp { get; private set; }

    public string Reason { get; private set; } = null!;

    public string Subsystem { get; private set; } = null!;

    public string? PluginTypeId { get; private set; }

    public Guid? PluginInstanceId { get; private set; }

    public Guid? WorkflowExecutionId { get; private set; }

    public Guid? ActorUserId { get; private set; }

    public DateTimeOffset FirstSeenUtc { get; private set; }

    public DateTimeOffset LastSeenUtc { get; private set; }

    public int OccurrenceCount { get; private set; }

    public void RecordOccurrence(DateTimeOffset lastSeenUtc, Guid? workflowExecutionId, int occurrences = 1)
    {
        OccurrenceCount += occurrences;
        if (lastSeenUtc >= LastSeenUtc)
        {
            LastSeenUtc = lastSeenUtc;
            WorkflowExecutionId = workflowExecutionId;
        }
    }

    private static string NormalizeRequired(string value, string paramName) =>
        string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Value is required.", paramName) : value.Trim();

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
