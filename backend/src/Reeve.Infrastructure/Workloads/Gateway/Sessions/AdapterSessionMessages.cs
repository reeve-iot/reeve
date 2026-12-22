using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Orleans;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

[GenerateSerializer, Immutable, Alias("reeve.adapters.AdapterSessionEntry")]
public sealed record AdapterSessionEntry(
    [property: Id(0), JsonPropertyName("instanceId")] Guid InstanceId,
    [property: Id(1), JsonPropertyName("sessionId")] Guid SessionId,
    [property: Id(2), JsonPropertyName("specHash")] string SpecHash,
    [property: Id(3), JsonPropertyName("protocolVersion")] string ProtocolVersion,
    [property: Id(4), JsonPropertyName("protocolMinSupported")] string ProtocolMinSupported,
    [property: Id(5), JsonPropertyName("appVersion")] string AppVersion,
    [property: Id(6), JsonPropertyName("apiSchema")] string? ApiSchema,
    [property: Id(7), JsonPropertyName("connectedAtUtc")] DateTimeOffset ConnectedAtUtc,
    [property: Id(8), JsonPropertyName("lastActivityUtc")] DateTimeOffset LastActivityUtc,
    [property: Id(9), JsonPropertyName("tokenExpiresAtUtc")] DateTimeOffset? TokenExpiresAtUtc)
{
    public static AdapterSessionEntry From(WorkloadSessionInfo session) => new(
        session.InstanceId, session.SessionId, session.SpecHash, session.Protocol.Version, session.Protocol.MinSupported,
        session.AppVersion, session.ApiSchema, session.ConnectedAtUtc, session.LastActivityUtc, session.TokenExpiresAtUtc);

    public WorkloadSessionInfo ToSession() => new(
        InstanceId, SessionId, SpecHash, new ProtocolRange(ProtocolVersion, ProtocolMinSupported), AppVersion, ApiSchema,
        ConnectedAtUtc, LastActivityUtc, TokenExpiresAtUtc);
}

[GenerateSerializer, Immutable, Alias("reeve.adapters.AdapterSessionList")]
public sealed record AdapterSessionList(
    [property: Id(0), JsonPropertyName("replicaId")] string ReplicaId,
    [property: Id(1), JsonPropertyName("startedAt")] DateTimeOffset StartedAt,
    [property: Id(2), JsonPropertyName("version")] long Version,
    [property: Id(3), JsonPropertyName("sessions")] ImmutableArray<AdapterSessionEntry> Sessions,
    [property: Id(4), JsonPropertyName("openedSessionId")] Guid? OpenedSessionId);

[GenerateSerializer, Immutable, Alias("reeve.adapters.AskAdapterSessions")]
public sealed record AskAdapterSessions;

[GenerateSerializer, Immutable, Alias("reeve.adapters.SendAdapterCommand")]
public sealed record SendAdapterCommand(
    [property: Id(0)] Guid WorkloadId,
    [property: Id(1)] string CommandKind,
    [property: Id(2)] Guid CorrelationId,
    [property: Id(3)] string? PayloadJson,
    [property: Id(4)] DateTimeOffset? ExpiresAtUtc,
    [property: Id(5)] TimeSpan? AwaitResponseFor)
{
    public static SendAdapterCommand From(Guid workloadId, AdapterCommand command, TimeSpan? awaitResponseFor) => new(
        workloadId, command.CommandKind, command.CorrelationId, command.PayloadJson, command.ExpiresAtUtc, awaitResponseFor);

    public AdapterCommand ToCommand() => new(CommandKind, CorrelationId, PayloadJson, ExpiresAtUtc);

    public override string ToString() => $"{nameof(SendAdapterCommand)} {CommandKind} for workload {WorkloadId}";
}

[GenerateSerializer, Immutable, Alias("reeve.adapters.AdapterCommandAnswer")]
public sealed record AdapterCommandAnswer(
    [property: Id(0)] WorkloadCommandAwaitStatus Status,
    [property: Id(1)] AdapterCommandAnswerBody? Response)
{
    public static AdapterCommandAnswer From(WorkloadCommandAwaitOutcome outcome) => new(
        outcome.Status, outcome.Response is { } response ? AdapterCommandAnswerBody.From(response) : null);

    public WorkloadCommandAwaitOutcome ToOutcome() => new(Status, Response?.ToResponse());
}

[GenerateSerializer, Immutable, Alias("reeve.adapters.AdapterCommandAnswerBody")]
public sealed record AdapterCommandAnswerBody(
    [property: Id(0)] Guid CorrelationId,
    [property: Id(1)] bool Success,
    [property: Id(2)] string? ErrorCode,
    [property: Id(3)] string? ErrorMessage,
    [property: Id(4)] string? PayloadJson,
    [property: Id(5)] double? DurationMs)
{
    public static AdapterCommandAnswerBody From(AdapterCommandResponse response) => new(
        response.CorrelationId, response.Success, response.ErrorCode, response.ErrorMessage, response.PayloadJson, response.DurationMs);

    public AdapterCommandResponse ToResponse() => new(CorrelationId, Success, ErrorCode, ErrorMessage, PayloadJson, DurationMs);

    public override string ToString() => $"{nameof(AdapterCommandAnswerBody)} {CorrelationId}";
}

[GenerateSerializer, Immutable, Alias("reeve.adapters.WorkloadSessionTerminateNudge")]
public sealed record WorkloadSessionTerminateNudge(
    [property: Id(0), JsonPropertyName("instanceId")] Guid InstanceId,
    [property: Id(1), JsonPropertyName("reason")] string Reason);
