namespace Reeve.Domain.Entities;

public enum WorkloadCommandState
{
    Pending = 0,

    Delivered = 1,

    Succeeded = 2,

    Failed = 3,

    TimedOut = 4
}

public sealed class WorkloadCommand
{
    private WorkloadCommand()
    {
    }

    private WorkloadCommand(
        Guid id,
        Guid instanceId,
        string kind,
        Guid correlationId,
        string? payloadJson,
        DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Command id is required.", nameof(id)) : id;
        InstanceId = instanceId == Guid.Empty
            ? throw new ArgumentException("Workload instance id is required.", nameof(instanceId))
            : instanceId;
        CorrelationId = correlationId == Guid.Empty
            ? throw new ArgumentException("Correlation id is required.", nameof(correlationId))
            : correlationId;
        Kind = string.IsNullOrWhiteSpace(kind)
            ? throw new ArgumentException("Command kind is required.", nameof(kind))
            : kind.Trim();
        PayloadJson = payloadJson;
        CreatedAtUtc = createdAtUtc;
        State = WorkloadCommandState.Pending;
    }

    public static WorkloadCommand Create(
        Guid id,
        Guid instanceId,
        string kind,
        Guid correlationId,
        string? payloadJson,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? deliverByUtc = null)
        => new(id, instanceId, kind, correlationId, payloadJson, createdAtUtc) { DeliverByUtc = deliverByUtc };

    public Guid Id { get; private set; }

    public Guid InstanceId { get; private set; }

    public string Kind { get; private set; } = null!;

    public Guid CorrelationId { get; private set; }

    public string? PayloadJson { get; private set; }

    public WorkloadCommandState State { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset? DeliverByUtc { get; private init; }

    public DateTimeOffset? RespondedAtUtc { get; private set; }

    public string? ResponseJson { get; private set; }

    public string? Error { get; private set; }

    public string? ErrorCode { get; private set; }

    public Guid? SentToSessionId { get; private set; }

    public int Version { get; private set; }

    internal const int MaxErrorLength = 1024;

    internal const int MaxErrorCodeLength = 128;

    public bool IsCompleted => State is WorkloadCommandState.Succeeded or WorkloadCommandState.Failed or WorkloadCommandState.TimedOut;

    private static string? Truncate(string? error) =>
        error is { Length: > MaxErrorLength } ? error[..MaxErrorLength] : error;

    private static string? TruncateCode(string? code) =>
        code is { Length: > MaxErrorCodeLength } ? code[..MaxErrorCodeLength] : code;

    public WorkloadCommand WithPayloads(string? payloadJson, string? responseJson)
    {
        var copy = (WorkloadCommand)MemberwiseClone();
        copy.PayloadJson = payloadJson;
        copy.ResponseJson = responseJson;
        return copy;
    }

    public WorkloadCommand WithUnreadableContent(string error, DateTimeOffset respondedAtUtc)
    {
        var copy = WithPayloads(null, null);
        copy.State = WorkloadCommandState.Failed;
        copy.Error = Truncate(error);
        copy.RespondedAtUtc = respondedAtUtc;
        return copy;
    }

    public void MarkDelivered()
    {
        if (State == WorkloadCommandState.Pending)
        {
            State = WorkloadCommandState.Delivered;
            PayloadJson = null;
            Version++;
        }
    }

    public void MarkSentTo(Guid sessionId)
    {
        SentToSessionId ??= sessionId;
    }

    public void CompleteWithResponse(bool success, string? responseJson, string? error, DateTimeOffset respondedAtUtc, string? errorCode = null)
    {
        if (IsCompleted)
        {
            return;
        }

        State = success ? WorkloadCommandState.Succeeded : WorkloadCommandState.Failed;
        PayloadJson = null;
        ResponseJson = responseJson;
        Error = success ? null : Truncate(error ?? (errorCode is null ? "Command failed without an error message." : null));
        ErrorCode = success ? null : TruncateCode(errorCode);
        RespondedAtUtc = respondedAtUtc;
        Version++;
    }

    public void Fail(string error, DateTimeOffset respondedAtUtc, string? errorCode = null)
    {
        if (IsCompleted)
        {
            return;
        }

        State = WorkloadCommandState.Failed;
        PayloadJson = null;
        Error = Truncate(string.IsNullOrWhiteSpace(error) ? "Command delivery failed." : error);
        ErrorCode = TruncateCode(errorCode);
        RespondedAtUtc = respondedAtUtc;
        Version++;
    }

    public void TimeOut(DateTimeOffset respondedAtUtc)
    {
        if (IsCompleted)
        {
            return;
        }

        State = WorkloadCommandState.TimedOut;
        PayloadJson = null;
        Error = "Timed out awaiting the workload command response.";
        RespondedAtUtc = respondedAtUtc;
        Version++;
    }
}
