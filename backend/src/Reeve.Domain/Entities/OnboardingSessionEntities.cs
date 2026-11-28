using System.Text;

namespace Reeve.Domain.Entities;

public enum OnboardingSessionStatus
{
    Pending,

    Commissioning,

    Succeeded,

    Failed,

    Cancelled
}

public enum OnboardingFailureKind
{
    None,

    Retryable,

    Terminal
}

public sealed class OnboardingSession
{
    internal const int MaxFailureReasonLength = 1024;

    private OnboardingSession()
    {
    }

    private OnboardingSession(
        string id,
        Guid principalId,
        string kind,
        Guid pluginInstanceId,
        DateTimeOffset createdAtUtc)
    {
        Id = string.IsNullOrWhiteSpace(id)
            ? throw new ArgumentException("Session id is required.", nameof(id))
            : id;
        PrincipalId = principalId == Guid.Empty
            ? throw new ArgumentException("Owning principal id is required.", nameof(principalId))
            : principalId;
        Kind = string.IsNullOrWhiteSpace(kind)
            ? throw new ArgumentException("Onboarding kind is required.", nameof(kind))
            : kind.Trim();
        PluginInstanceId = pluginInstanceId == Guid.Empty
            ? throw new ArgumentException("Plugin instance id is required.", nameof(pluginInstanceId))
            : pluginInstanceId;
        CreatedAtUtc = createdAtUtc;
        LastActivityAtUtc = createdAtUtc;
        Status = OnboardingSessionStatus.Pending;
        FailureKind = OnboardingFailureKind.None;
    }

    public static OnboardingSession Create(
        string id,
        Guid principalId,
        string kind,
        Guid pluginInstanceId,
        DateTimeOffset createdAtUtc)
        => new(id, principalId, kind, pluginInstanceId, createdAtUtc);

    public string Id { get; private set; } = null!;

    public Guid PrincipalId { get; private set; }

    public string Kind { get; private set; } = null!;

    public Guid PluginInstanceId { get; private set; }

    public OnboardingSessionStatus Status { get; private set; }

    public string? NodeId { get; private set; }

    public OnboardingFailureKind FailureKind { get; private set; }

    public string? FailureReason { get; private set; }

    public string? DeviceRef { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset LastActivityAtUtc { get; private set; }

    public DateTimeOffset? CommissioningStartedAtUtc { get; private set; }

    public DateTimeOffset? NodeCommissionedAtUtc { get; private set; }

    public DateTimeOffset? CompletedAtUtc { get; private set; }

    public int Version { get; private set; }

    public bool IsTerminal => Status is OnboardingSessionStatus.Succeeded
        or OnboardingSessionStatus.Failed
        or OnboardingSessionStatus.Cancelled;

    public void Touch(DateTimeOffset nowUtc)
    {
        if (Status == OnboardingSessionStatus.Pending)
        {
            LastActivityAtUtc = nowUtc;
            Version++;
        }
    }

    public void BeginCommissioning(DateTimeOffset nowUtc)
    {
        RequireStatus(OnboardingSessionStatus.Pending, nameof(BeginCommissioning));
        Status = OnboardingSessionStatus.Commissioning;
        CommissioningStartedAtUtc = nowUtc;
        LastActivityAtUtc = nowUtc;
        Version++;
    }

    public void RecordCommissionedNode(string nodeId, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            throw new ArgumentException("Node id is required.", nameof(nodeId));
        }

        RequireStatus(OnboardingSessionStatus.Commissioning, nameof(RecordCommissionedNode));
        NodeId = nodeId.Trim();
        NodeCommissionedAtUtc = nowUtc;
        LastActivityAtUtc = nowUtc;
        Version++;
    }

    public void ReclaimForCommissionedNode(string nodeId, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            throw new ArgumentException("Node id is required.", nameof(nodeId));
        }

        var trimmed = nodeId.Trim();
        if (NodeId == trimmed && Status is OnboardingSessionStatus.Commissioning or OnboardingSessionStatus.Succeeded)
        {
            return;
        }

        if ((NodeId is not null && NodeId != trimmed)
            || Status is OnboardingSessionStatus.Succeeded or OnboardingSessionStatus.Cancelled)
        {
            throw new InvalidOperationException(
                $"{nameof(ReclaimForCommissionedNode)} cannot attach node '{trimmed}' to a session that is "
                + $"{Status} with node '{NodeId ?? "<none>"}'.");
        }

        if (CommissioningStartedAtUtc is null)
        {
            throw new InvalidOperationException(
                $"{nameof(ReclaimForCommissionedNode)} requires a session that began commissioning but "
                + $"'{Id}' never did.");
        }

        if (Status == OnboardingSessionStatus.Commissioning)
        {
            RecordCommissionedNode(trimmed, nowUtc);
            return;
        }

        Status = OnboardingSessionStatus.Commissioning;
        FailureKind = OnboardingFailureKind.None;
        FailureReason = null;
        CompletedAtUtc = null;
        NodeId = trimmed;
        NodeCommissionedAtUtc = nowUtc;
        LastActivityAtUtc = nowUtc;
        Version++;
    }

    public void EscalateRetryableFailureToTerminal(string reason, DateTimeOffset nowUtc)
    {
        if (Status != OnboardingSessionStatus.Failed || FailureKind != OnboardingFailureKind.Retryable)
        {
            return;
        }

        FailureKind = OnboardingFailureKind.Terminal;
        FailureReason = Truncate(string.IsNullOrWhiteSpace(reason) ? "Onboarding failed." : reason.Trim());
        CompletedAtUtc = nowUtc;
        LastActivityAtUtc = nowUtc;
        Version++;
    }

    public void Succeed(string deviceRef, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(deviceRef))
        {
            throw new ArgumentException("Device ref is required.", nameof(deviceRef));
        }

        RequireStatus(OnboardingSessionStatus.Commissioning, nameof(Succeed));
        Status = OnboardingSessionStatus.Succeeded;
        DeviceRef = deviceRef.Trim();
        CompletedAtUtc = nowUtc;
        LastActivityAtUtc = nowUtc;
        Version++;
    }

    public void Fail(OnboardingFailureKind kind, string reason, DateTimeOffset nowUtc)
    {
        if (kind == OnboardingFailureKind.None)
        {
            throw new ArgumentException("A failure must be Retryable or Terminal.", nameof(kind));
        }

        if (IsTerminal)
        {
            return;
        }

        Status = OnboardingSessionStatus.Failed;
        FailureKind = kind;
        FailureReason = Truncate(string.IsNullOrWhiteSpace(reason) ? "Onboarding failed." : reason.Trim());
        CompletedAtUtc = nowUtc;
        LastActivityAtUtc = nowUtc;
        Version++;
    }

    public void Cancel(DateTimeOffset nowUtc)
    {
        RequireStatus(OnboardingSessionStatus.Pending, nameof(Cancel));
        Status = OnboardingSessionStatus.Cancelled;
        CompletedAtUtc = nowUtc;
        LastActivityAtUtc = nowUtc;
        Version++;
    }

    public void ReopenForRetry(DateTimeOffset nowUtc)
    {
        if (Status != OnboardingSessionStatus.Failed || FailureKind != OnboardingFailureKind.Retryable)
        {
            throw new InvalidOperationException(
                $"{nameof(ReopenForRetry)} requires a Retryable failure but the session is {Status} / {FailureKind}.");
        }

        Status = OnboardingSessionStatus.Pending;
        FailureKind = OnboardingFailureKind.None;
        FailureReason = null;
        CompletedAtUtc = null;
        LastActivityAtUtc = nowUtc;
        Version++;
    }

    private void RequireStatus(OnboardingSessionStatus expected, string operation)
    {
        if (Status != expected)
        {
            throw new InvalidOperationException(
                $"{operation} requires status {expected} but the session is {Status}.");
        }
    }

    private static string Truncate(string value) =>
        value.Length > MaxFailureReasonLength ? value[..MaxFailureReasonLength] : value;

    public override string ToString()
    {
        var builder = new StringBuilder("OnboardingSession { ");
        builder.Append("Id = ").Append(Id)
               .Append(", PrincipalId = ").Append(PrincipalId)
               .Append(", Kind = ").Append(Kind)
               .Append(", PluginInstanceId = ").Append(PluginInstanceId)
               .Append(", Status = ").Append(Status)
               .Append(", NodeId = ").Append(NodeId ?? "<none>")
               .Append(", FailureKind = ").Append(FailureKind)
               .Append(" }");
        return builder.ToString();
    }
}
